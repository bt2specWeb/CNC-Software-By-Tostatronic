using Tostatronic.Cnc.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Tostatronic.Cnc.Core.Config;
using Tostatronic.Cnc.Core.GCode;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Motion;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.Core.Machine;

/// <summary>
/// Orquestador para CNC genéricas con firmware GRBL 1.1 (3018 y similares). A diferencia de
/// la Wegstr —donde la PC genera cada paso— aquí la máquina interpreta G-code: se le mandan
/// líneas y ella planea el movimiento. Ofrece lo mismo que <see cref="MachineController"/>:
/// conexión, posición de trabajo, jog continuo y por pasos ($J=), ceros (G10 L20), husillo,
/// IR A CERO, IR A POSICIÓN, trabajos de G-code con pausa (feed hold) y cambio de herramienta,
/// calibración de altura con sonda (G38) aplicada al trabajo, y paro de emergencia.
/// </summary>
public sealed class GrblController : IMachineController
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private GrblLink? _link;
    private ISerialLink? _serial;
    private CancellationTokenSource _estopCts = new();
    private readonly SemaphoreSlim _activity = new(1, 1);
    private readonly Dictionary<int, double> _grblSettings = new();
    private volatile GrblState _grblState = GrblState.Unknown;
    private int _grblSubState;
    private int _feedOv = 100, _rapidOv = 100;
    private long _lastOverrideTicks;
    private int _speedPercent = 100;
    private bool _expectReset;

    // jog continuo
    private readonly int[] _jogDir = new int[3];
    private Task? _jogTask;

    // calibración en curso (para dibujar sus puntos)
    private LevelingMap? _calibMap;
    private int _calibDone;

    public int ResponseTimeoutMs { get; set; } = 2000;

    public MachineSettings Settings { get; }

    public GrblController(MachineSettings? settings = null)
    {
        Settings = settings ?? MachineSettings.Load();
    }

    // ---- estado observable ----

    public MachineKind Kind => MachineKind.Grbl;
    public double Xmm { get; private set; }
    public double Ymm { get; private set; }
    public double Zmm { get; private set; }
    /// <summary>Posición de máquina (mm), la que reporta GRBL sin el cero de trabajo.</summary>
    public double MachineZmm { get; private set; }

    public bool SpindleOn { get; private set; }
    public MachineStatus Status { get; private set; } = MachineStatus.SinConexion;
    public bool IsConnected => _link != null;
    public bool SimulationMode { get; set; }
    public SimulatedGrbl? Simulator { get; private set; }
    public bool ProbeLatch => false;
    public string FirmwareVersion { get; private set; } = "";

    public int SpeedPercent
    {
        get => _speedPercent;
        set
        {
            _speedPercent = Math.Clamp(value, 10, 100);
            ApplyOverrides(force: true);
        }
    }

    public GCodeProgram? Program { get; private set; }
    public GrblJob? Job { get; private set; }
    IJobInfo? IMachineController.Job => Job;

    public LevelingMap? Leveling { get; private set; }
    public bool HasPausedCalibration => false; // un GRBL que se reconecta pierde su posición: no se reanuda
    public LevelingMap? CalibrationMap => _calibMap;
    public int CalibrationDone => _calibDone;
    public bool ApplyLeveling { get; set; }

    public bool SupportsConsoleCommands => true;

    public event Action<int, int, double>? LevelingProgress;
    public event Action? Changed;
    public event Action<string>? Log;
    public event Action<string>? Warning;
    public event Action<byte[], bool>? RawTraffic;

    internal void RaiseChanged() => Changed?.Invoke();
    internal void RaiseLog(string msg) => Log?.Invoke(msg);
    internal void RaiseWarning(string msg) => Warning?.Invoke(msg);

    internal void SetStatus(MachineStatus status)
    {
        if (Status == status) return;
        Status = status;
        Changed?.Invoke();
    }

    internal void SetSpindleFlag(bool on)
    {
        if (SpindleOn == on) return;
        SpindleOn = on;
        Changed?.Invoke();
    }

    internal CancellationToken EstopToken => _estopCts.Token;
    internal GrblLink? Link => _link;
    internal GrblState GrblState => _grblState;
    internal int GrblSubState => _grblSubState;
    internal bool TryAcquireActivity() => _activity.Wait(0);
    internal Task AcquireActivityAsync(CancellationToken ct) => _activity.WaitAsync(ct);

    internal void ReleaseActivity()
    {
        try { _activity.Release(); }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    internal static string N(double v) => v.ToString("0.###", Inv);

    /// <summary>Estado de reposo que corresponde ahora: alarma si GRBL está bloqueado.</summary>
    private MachineStatus RestStatus =>
        !IsConnected ? MachineStatus.SinConexion
        : _grblState == GrblState.Alarm ? MachineStatus.Alarma
        : MachineStatus.Inactivo;

    /// <summary>RPM para M3 cuando no se indica: el ajuste del usuario o el máximo de GRBL ($30).</summary>
    public double DefaultSpindleRpm =>
        Settings.GrblSpindleRpm > 0 ? Settings.GrblSpindleRpm
        : _grblSettings.TryGetValue(30, out double max) && max > 0 ? max
        : 1000;

    // ---- conexión ----

    public async Task<bool> ConnectAsync(string? portName = null)
    {
        Disconnect();
        ISerialLink serial;
        if (SimulationMode)
        {
            Simulator = new SimulatedGrbl
            {
                // placa simulada 5 mm abajo del punto de arranque, con una ligera inclinación
                SurfaceZMm = (x, y) => -5.0 + 0.012 * x - 0.008 * y,
            };
            serial = Simulator;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(portName))
            {
                RaiseWarning(DiagnosticLanguage.Text("Selecciona un puerto o usa Buscar.", "Select a port or use Find."));
                return false;
            }
            serial = new SerialPortLink(portName, Settings.GrblBaudRate);
        }

        GrblLink? link = null;
        try
        {
            link = new GrblLink(serial) { TimeoutMs = ResponseTimeoutMs };
            link.Traffic += OnTraffic;
            serial.Open();
            RaiseLog((DiagnosticLanguage.English ? $"Opening {serial.Name} at {(SimulationMode ? 115200 : Settings.GrblBaudRate)} baud; waiting for GRBL…" : $"Abriendo {serial.Name} a {(SimulationMode ? 115200 : Settings.GrblBaudRate)} baudios; esperando a GRBL…"));
            string? welcome = await link.HandshakeAsync(SimulationMode ? 1500 : 2500).ConfigureAwait(false);
            if (welcome == null)
            {
                link.Dispose();
                serial.Dispose();
                Simulator = null;
                RaiseWarning((DiagnosticLanguage.English ? $"No GRBL detected on {serial.Name} (no response). Check the port and baud rate ({Settings.GrblBaudRate})." : $"No hay un GRBL en {serial.Name} (no respondió). Revisa el puerto y los baudios ({Settings.GrblBaudRate})."));
                return false;
            }

            _serial = serial;
            _link = link;
            _estopCts.Dispose();
            _estopCts = new CancellationTokenSource();
            _feedOv = _rapidOv = 100;
            _grblSettings.Clear();
            link.StatusReceived += OnStatus;
            link.AlarmReceived += OnAlarm;
            link.WelcomeReceived += OnWelcome;
            link.SettingReceived += OnSetting;
            link.MessageReceived += OnMessage;
            link.SetPolling(200);

            FirmwareVersion = welcome.Length > 0 ? welcome.Split('[')[0].Trim() : "GRBL";
            RaiseLog((DiagnosticLanguage.English ? $"Connected to {serial.Name}: {FirmwareVersion}." : $"Conectado a {serial.Name}: {FirmwareVersion}."));
            if (welcome.Length > 0 && !welcome.Contains("1.1", StringComparison.Ordinal))
                RaiseWarning((DiagnosticLanguage.English ? $"This application is designed for GRBL 1.1 and the machine reports \"{FirmwareVersion}\"; " : $"Esta aplicación está hecha para GRBL 1.1 y la máquina reporta \"{FirmwareVersion}\"; ") +
                             DiagnosticLanguage.Text("el jog y los porcentajes de velocidad pueden no funcionar.", "jogging and speed overrides may not work."));

            await link.SendLineAsync("$$", _estopCts.Token).ConfigureAwait(false);
            ReviewSettings();

            var st = await link.QueryStatusAsync(_estopCts.Token).ConfigureAwait(false);
            OnStatus(st);
            if (st.State == GrblState.Alarm)
            {
                SetStatus(MachineStatus.Alarma);
                RaiseWarning(DiagnosticLanguage.Text("GRBL arrancó bloqueado (alarma). Pulsa DESBLOQUEAR, o haz homing escribiendo $H en la consola.", "GRBL started locked (alarm). Click UNLOCK or home by entering $H in the console."));
            }
            else
            {
                await link.SendLineAsync("G21 G90 G94 G17", _estopCts.Token).ConfigureAwait(false);
                SetStatus(MachineStatus.Inactivo);
            }
            ApplyOverrides(force: true);
            Changed?.Invoke();
            return true;
        }
        catch (Exception ex)
        {
            _link = null;
            _serial = null;
            Simulator = null;
            link?.Dispose();
            serial.Dispose();
            SetStatus(MachineStatus.SinConexion);
            RaiseWarning(ex is MachineTimeoutException
                ? (DiagnosticLanguage.English ? $"GRBL stopped responding on {serial.Name} while connecting." : $"GRBL dejó de responder en {serial.Name} durante la conexión.")
                : (DiagnosticLanguage.English ? $"Could not open {serial.Name}: {ex.Message}" : $"No se pudo abrir {serial.Name}: {ex.Message}"));
            return false;
        }
    }

    private void ReviewSettings()
    {
        if (_link == null) return;
        if (_grblSettings.TryGetValue(13, out double inches) && inches != 0)
        {
            _link.ReportInches = true;
            RaiseLog(DiagnosticLanguage.Text("GRBL reporta en pulgadas ($13=1); las posiciones se convierten a mm.", "GRBL reports in inches ($13=1); positions are converted to mm."));
        }
        if (_grblSettings.TryGetValue(32, out double laser) && laser != 0)
            RaiseWarning(DiagnosticLanguage.Text("GRBL está en modo láser ($32=1). Para fresar pon $32=0 desde la consola.", "GRBL is in laser mode ($32=1). For milling, set $32=0 in the console."));
        if (_grblSettings.TryGetValue(130, out double tx) && _grblSettings.TryGetValue(131, out double ty))
            RaiseLog((DiagnosticLanguage.English ? $"Travel configured in GRBL: X {tx:F0} mm, Y {ty:F0} mm ($130/$131)." : $"Recorrido configurado en GRBL: X {tx:F0} mm, Y {ty:F0} mm ($130/$131). ") +
                     (DiagnosticLanguage.English ? $"Maximum spindle speed {DefaultSpindleRpm:F0} RPM ($30)." : $"Husillo máximo {DefaultSpindleRpm:F0} RPM ($30)."));
    }

    public async Task<string?> SearchPortsAsync()
    {
        var ports = SerialPortLink.GetPortNames();
        if (ports.Length == 0)
        {
            RaiseLog(DiagnosticLanguage.Text("No hay puertos seriales en el sistema.", "No serial ports found on the system."));
            return null;
        }
        foreach (var name in ports)
        {
            RaiseLog((DiagnosticLanguage.English ? $"Testing port {name} (GRBL, {Settings.GrblBaudRate} baud)…" : $"Probando puerto {name} (GRBL, {Settings.GrblBaudRate} baudios)…"));
            ISerialLink? serial = null;
            GrblLink? link = null;
            try
            {
                serial = new SerialPortLink(name, Settings.GrblBaudRate);
                link = new GrblLink(serial);
                serial.Open();
                string? welcome = await link.HandshakeAsync().ConfigureAwait(false);
                if (welcome != null)
                {
                    RaiseLog((DiagnosticLanguage.English ? $"GRBL found on {name}{(welcome.Length > 0 ? ": " + welcome.Split('[')[0].Trim() : "")}." : $"GRBL encontrado en {name}{(welcome.Length > 0 ? ": " + welcome.Split('[')[0].Trim() : "")}."));
                    return name;
                }
            }
            catch (Exception ex)
            {
                RaiseLog($"  {name}: {ex.Message}");
            }
            finally
            {
                link?.Dispose();
                serial?.Dispose();
            }
        }
        RaiseLog(DiagnosticLanguage.Text("No se encontró un GRBL en ningún puerto.", "No GRBL controller was found on any port."));
        return null;
    }

    public void Disconnect()
    {
        StopAllJog();
        _estopCts.Cancel();
        Job?.Discard();
        Job = Program != null ? new GrblJob(this, Program) : null;
        if (_link != null)
        {
            _link.StatusReceived -= OnStatus;
            _link.AlarmReceived -= OnAlarm;
            _link.WelcomeReceived -= OnWelcome;
            _link.SettingReceived -= OnSetting;
            _link.MessageReceived -= OnMessage;
            _link.Traffic -= OnTraffic;
            _link.Dispose();
            _link = null;
        }
        _serial?.Dispose();
        _serial = null;
        Simulator = null;
        _grblState = GrblState.Unknown;
        _calibMap = null;
        SetSpindleFlag(false);
        SetStatus(MachineStatus.SinConexion);
        Changed?.Invoke();
    }

    // ---- lo que llega de GRBL ----

    private void OnTraffic(string text, bool outgoing) =>
        RawTraffic?.Invoke(Encoding.ASCII.GetBytes(text), outgoing);

    private void OnSetting(int n, double v)
    {
        lock (_grblSettings) _grblSettings[n] = v;
    }

    private void OnMessage(string line)
    {
        // [MSG:…], [VER:…], [GC:…] y demás: útiles en la consola
        if (line.StartsWith("[PRB:", StringComparison.Ordinal)) return;
        RaiseLog("GRBL: " + line);
    }

    private void OnStatus(GrblStatus s)
    {
        bool moved = Math.Abs(s.Wx - Xmm) > 1e-9 || Math.Abs(s.Wy - Ymm) > 1e-9 || Math.Abs(s.Wz - Zmm) > 1e-9;
        Xmm = s.Wx; Ymm = s.Wy; Zmm = s.Wz;
        MachineZmm = s.Mz;
        var prevState = _grblState;
        _grblState = s.State;
        _grblSubState = s.SubState;

        if (s.FeedOverride is int f && Environment.TickCount64 - _lastOverrideTicks > 500)
        {
            _feedOv = f;
            if (s.RapidOverride is int r) _rapidOv = r;
            ApplyOverrides(force: false);
        }

        if (s.State == GrblState.Alarm && Status is MachineStatus.Inactivo or MachineStatus.Detenido or MachineStatus.Terminado)
            SetStatus(MachineStatus.Alarma);
        else if (s.State != GrblState.Alarm && Status == MachineStatus.Alarma)
            SetStatus(MachineStatus.Inactivo);

        if (moved || prevState != s.State) Changed?.Invoke();
    }

    private void OnAlarm(int code)
    {
        _grblState = GrblState.Alarm;
        SetSpindleFlag(false);
        RaiseWarning((DiagnosticLanguage.English ? $"GRBL ALARM {code}: {GrblMessages.Alarm(code)}. Click UNLOCK to continue " : $"ALARMA {code} de GRBL: {GrblMessages.Alarm(code)}. Pulsa DESBLOQUEAR para seguir ") +
                     DiagnosticLanguage.Text("(y vuelve a fijar los ceros si la posición se perdió).", "(and reset the work zeros if position was lost)."));
        if (Status is MachineStatus.Inactivo or MachineStatus.Detenido or MachineStatus.Terminado)
            SetStatus(MachineStatus.Alarma);
    }

    private void OnWelcome(string line)
    {
        // GRBL se reinició: porcentajes y husillo vuelven a sus valores de arranque
        _feedOv = _rapidOv = 100;
        _lastOverrideTicks = 0;
        SetSpindleFlag(false);
        if (_expectReset)
            _expectReset = false;
        else if (IsConnected)
            RaiseWarning(DiagnosticLanguage.Text("GRBL se reinició por su cuenta (botón de reset o falla de alimentación); revisa los ceros.", "GRBL reset unexpectedly (reset button or power failure); check the work zeros."));
        ApplyOverrides(force: true);
    }

    /// <summary>
    /// Lleva el porcentaje de avance de GRBL al de la barra de velocidad (10–100 %, en pasos
    /// de 10 y de 1) y el de los rápidos a 100/50/25 %. El jog no usa estos porcentajes: su
    /// avance ya sale multiplicado.
    /// </summary>
    private void ApplyOverrides(bool force)
    {
        var link = _link;
        if (link == null) return;
        int want = Math.Clamp(_speedPercent, 10, 100);
        int diff = want - _feedOv;
        bool sent = false;
        while (diff >= 10) { link.SendRealtime(0x91); diff -= 10; sent = true; }
        while (diff <= -10) { link.SendRealtime(0x92); diff += 10; sent = true; }
        while (diff > 0) { link.SendRealtime(0x93); diff--; sent = true; }
        while (diff < 0) { link.SendRealtime(0x94); diff++; sent = true; }
        _feedOv = want;

        int wantRapid = want >= 75 ? 100 : want >= 40 ? 50 : 25;
        if (wantRapid != _rapidOv || force)
        {
            link.SendRealtime(wantRapid switch { 100 => (byte)0x95, 50 => (byte)0x96, _ => (byte)0x97 });
            _rapidOv = wantRapid;
            sent = true;
        }
        if (sent) _lastOverrideTicks = Environment.TickCount64;
    }

    // ---- envío ----

    internal Task SendAsync(string line, CancellationToken ct, bool watchdog = true)
    {
        var link = _link ?? throw new InvalidOperationException(DiagnosticLanguage.Text("Sin conexión.", "Not connected."));
        return link.SendLineAsync(line, ct, watchdog);
    }

    /// <summary>Espera a que GRBL termine todo lo que tiene en cola (el "ok" de un G4 llega con la máquina quieta).</summary>
    internal Task SyncAsync(CancellationToken ct) => SendAsync("G4 P0.01", ct);

    /// <summary>Espera a que GRBL quede en reposo (dos reportes seguidos en Idle). Para jogs.</summary>
    internal async Task WaitIdleAsync(CancellationToken ct)
    {
        var link = _link ?? throw new InvalidOperationException(DiagnosticLanguage.Text("Sin conexión.", "Not connected."));
        int idle = 0;
        while (idle < 2)
        {
            var st = await link.QueryStatusAsync(ct).ConfigureAwait(false);
            if (st.State == GrblState.Alarm) throw new GrblAlarmException(0);
            idle = st.State == GrblState.Idle ? idle + 1 : 0;
            if (idle < 2) await Task.Delay(40, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Estado de GRBL recién consultado (actualiza la posición de trabajo).</summary>
    internal async Task<GrblStatus> FreshStatusAsync(CancellationToken ct)
    {
        var link = _link ?? throw new InvalidOperationException(DiagnosticLanguage.Text("Sin conexión.", "Not connected."));
        var st = await link.QueryStatusAsync(ct).ConfigureAwait(false);
        st = await link.QueryStatusAsync(ct).ConfigureAwait(false); // el segundo ya trae el WCO vigente
        OnStatus(st);
        return st;
    }

    /// <summary>
    /// Ejecuta una operación manual con la actividad tomada, traduciendo los fallos de GRBL en
    /// avisos. Devuelve true si terminó bien.
    /// </summary>
    private async Task<bool> RunAsync(MachineStatus busy, Func<CancellationToken, Task> body, string what)
    {
        if (!IsConnected) return false;
        if (!TryAcquireActivity())
        {
            RaiseWarning(DiagnosticLanguage.Text("Hay otra operación en curso.", "Another operation is in progress."));
            return false;
        }
        var prev = Status;
        SetStatus(busy);
        try
        {
            await body(_estopCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) { }
        catch (MachineTimeoutException) { RaiseWarning((DiagnosticLanguage.English ? $"GRBL stopped responding ({what}). Check the USB cable." : $"GRBL dejó de responder ({what}). Revisa el cable USB.")); }
        catch (GrblErrorException ex) { RaiseWarning(ex.Message); }
        catch (GrblAlarmException ex) { if (ex.Code == 0) RaiseWarning(DiagnosticLanguage.Text("GRBL está en alarma: pulsa DESBLOQUEAR.", "GRBL is in alarm: click UNLOCK.")); }
        catch (GrblResetException) { RaiseWarning((DiagnosticLanguage.English ? $"GRBL reset ({what})." : $"GRBL se reinició ({what}).")); }
        catch (ProbeAbortException ex) { RaiseWarning(ex.Message); }
        catch (Exception ex) { RaiseWarning($"Error ({what}): {ex.Message}"); }
        finally
        {
            if (Status == busy)
                SetStatus(prev is MachineStatus.Pausado or MachineStatus.EsperandoHerramienta
                        or MachineStatus.Detenido or MachineStatus.Terminado && _grblState != GrblState.Alarm
                    ? prev
                    : RestStatus);
            ReleaseActivity();
        }
        return false;
    }

    private bool BusyWithJob(bool warn = true)
    {
        if (Status is MachineStatus.Ejecutando or MachineStatus.Pausado or MachineStatus.Regresando
            or MachineStatus.Calibrando)
        {
            if (warn) RaiseWarning(DiagnosticLanguage.Text("Hay un trabajo en curso; detenlo antes (en pausa GRBL no acepta movimientos manuales).", "A job is running; stop it first (GRBL does not accept manual movement while paused)."));
            return true;
        }
        return false;
    }

    private bool Locked()
    {
        if (_grblState != GrblState.Alarm) return false;
        RaiseWarning(DiagnosticLanguage.Text("GRBL está bloqueado por una alarma: pulsa DESBLOQUEAR.", "GRBL is locked by an alarm: click UNLOCK."));
        return true;
    }

    // ---- consola y desbloqueo ----

    public async Task UnlockAsync()
    {
        if (!IsConnected) return;
        if (await RunAsync(Status, async ct =>
            {
                await SendAsync("$X", ct).ConfigureAwait(false);
                await SendAsync("G21 G90 G94 G17", ct).ConfigureAwait(false);
                await FreshStatusAsync(ct).ConfigureAwait(false);
            }, DiagnosticLanguage.Text("desbloqueo", "unlock")).ConfigureAwait(false))
        {
            RaiseLog(DiagnosticLanguage.Text("GRBL desbloqueado. Si hubo un choque o un reinicio en movimiento, vuelve a fijar los ceros.", "GRBL unlocked. If a crash or reset occurred during movement, set the work zeros again."));
            if (Status == MachineStatus.Alarma) SetStatus(MachineStatus.Inactivo);
        }
    }

    public async Task SendConsoleCommandAsync(string command)
    {
        command = command.Trim();
        if (command.Length == 0 || !IsConnected) return;
        if (BusyWithJob()) return;
        if (await RunAsync(Status, async ct =>
            {
                // sin vigilancia: un $H puede tardar y GRBL no contesta el estado mientras tanto
                await SendAsync(command, ct, watchdog: false).ConfigureAwait(false);
                if (command.StartsWith("$") && command.Contains('='))
                    await SendAsync("$$", ct).ConfigureAwait(false); // releer los ajustes cambiados
            }, DiagnosticLanguage.Text("comando de consola", "console command")).ConfigureAwait(false))
        {
            if (command.StartsWith("$") && command.Contains('=')) ReviewSettings();
        }
    }

    // ---- ceros ----

    public void ZeroAxis(Axis axis) => _ = ZeroAsync(axis.ToString() + "0", (DiagnosticLanguage.English ? $"Work zero for {axis} set." : $"Cero de trabajo {axis} fijado."));

    public void ZeroAll() => _ = ZeroAsync("X0 Y0 Z0", DiagnosticLanguage.Text("Cero de trabajo X Y Z fijado.", "X Y Z work zeros set."));

    private async Task ZeroAsync(string axes, string done)
    {
        if (!IsConnected || BusyWithJob() || Locked()) return;
        if (await RunAsync(Status, async ct =>
            {
                // P0 = el sistema de coordenadas activo (G54 de fábrica); queda guardado en GRBL
                await SendAsync("G10 L20 P0 " + axes, ct).ConfigureAwait(false);
                await FreshStatusAsync(ct).ConfigureAwait(false);
            }, DiagnosticLanguage.Text("fijar cero", "set zero")).ConfigureAwait(false))
            RaiseLog(done);
    }

    // ---- husillo ----

    public async Task SetSpindleAsync(bool on)
    {
        if (!IsConnected) return;
        if (BusyWithJob(warn: false))
        {
            RaiseWarning(DiagnosticLanguage.Text("Con un trabajo en curso el husillo lo maneja el G-code; usa PARADA para apagarlo.", "During a job, the G-code controls the spindle; use STOP to switch it off."));
            return;
        }
        if (Locked()) return;
        if (await RunAsync(Status, ct => SendAsync(on ? $"M3 S{N(DefaultSpindleRpm)}" : "M5", ct), DiagnosticLanguage.Text("husillo", "spindle")).ConfigureAwait(false))
        {
            SetSpindleFlag(on);
            RaiseLog(on ? (DiagnosticLanguage.English ? $"Spindle on (S{N(DefaultSpindleRpm)})." : $"Husillo encendido (S{N(DefaultSpindleRpm)}).") : DiagnosticLanguage.Text("Husillo apagado.", "Spindle off."));
        }
    }

    // ---- jog ----

    private bool AnyJog => _jogDir[0] != 0 || _jogDir[1] != 0 || _jogDir[2] != 0;

    private double JogFeed(bool onlyZ) =>
        Math.Max(1.0, (onlyZ ? Settings.GrblJogFeedZMmMin : Settings.GrblJogFeedMmMin) * _speedPercent / 100.0);

    public void StartJog(Axis axis, int direction)
    {
        if (!IsConnected || direction == 0) return;
        if (BusyWithJob(warn: false) || Status is MachineStatus.YendoACero) return;
        if (Locked()) return;
        _jogDir[(int)axis] = Math.Sign(direction);
        if (_jogTask is null or { IsCompleted: true })
            _jogTask = Task.Run(JogLoopAsync);
    }

    public void StopJog(Axis axis) => _jogDir[(int)axis] = 0;

    public void StopAllJog() => _jogDir[0] = _jogDir[1] = _jogDir[2] = 0;

    /// <summary>
    /// Jog continuo como recomienda GRBL: mientras se mantiene el botón se mandan tramos cortos
    /// ($J=G91…) que el planeador une a velocidad constante, manteniendo solo una fracción de
    /// segundo en cola; al soltar se cancela el jog (0x85) y la máquina frena. Si la PC se
    /// colgara, la máquina se detiene sola al acabarse lo poco que tiene en cola.
    /// </summary>
    private async Task JogLoopAsync()
    {
        bool ok = await RunAsync(MachineStatus.Jog, async ct =>
        {
            const double dt = 0.15; // segundos de movimiento por tramo
            var sw = Stopwatch.StartNew();
            double aheadUntil = 0;
            try
            {
                while (AnyJog && IsConnected)
                {
                    ct.ThrowIfCancellationRequested();
                    double now = sw.Elapsed.TotalSeconds;
                    if (aheadUntil - now < 1.5 * dt)
                    {
                        int dx = _jogDir[0], dy = _jogDir[1], dz = _jogDir[2];
                        if (dx == 0 && dy == 0 && dz == 0) break;
                        bool onlyZ = dx == 0 && dy == 0;
                        double feed = JogFeed(onlyZ);
                        double d = feed / 60.0 * dt;
                        double dzMm = Math.Min(d, JogFeed(true) / 60.0 * dt);
                        var sb = new StringBuilder("$J=G91 G21");
                        if (dx != 0) sb.Append(" X").Append(N(dx * d));
                        if (dy != 0) sb.Append(" Y").Append(N(dy * d));
                        if (dz != 0) sb.Append(" Z").Append(N(dz * dzMm));
                        sb.Append(" F").Append(N(feed));
                        await SendAsync(sb.ToString(), ct).ConfigureAwait(false);
                        aheadUntil = Math.Max(now, aheadUntil) + dt;
                    }
                    else
                    {
                        await Task.Delay(10, ct).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                StopAllJog();
                _link?.SendRealtime(GrblLink.JogCancel);
            }
            await WaitIdleAsync(ct).ConfigureAwait(false);
        }, "jog").ConfigureAwait(false);
        if (!ok) StopAllJog();
    }

    /// <summary>Jog por paso fijo (0.01 / 0.1 / 1 / 10 mm).</summary>
    public async Task JogStepAsync(Axis axis, int direction, double mm)
    {
        if (!IsConnected || direction == 0) return;
        if (BusyWithJob(warn: false) || Locked()) return;
        await RunAsync(MachineStatus.Jog, async ct =>
        {
            await SendAsync($"$J=G91 G21 {axis}{N(mm * Math.Sign(direction))} F{N(JogFeed(axis == Axis.Z))}", ct).ConfigureAwait(false);
            await WaitIdleAsync(ct).ConfigureAwait(false);
        }, "jog").ConfigureAwait(false);
    }

    /// <summary>Movimiento manual a una posición de trabajo (jog absoluto) y espera a que termine.</summary>
    private async Task JogToAsync(double? x, double? y, double? z, CancellationToken ct)
    {
        if (x == null && y == null && z == null) return;
        var sb = new StringBuilder("$J=G90 G21");
        if (x is double vx) sb.Append(" X").Append(N(vx));
        if (y is double vy) sb.Append(" Y").Append(N(vy));
        if (z is double vz) sb.Append(" Z").Append(N(vz));
        sb.Append(" F").Append(N(JogFeed(x == null && y == null)));
        await SendAsync(sb.ToString(), ct).ConfigureAwait(false);
        await WaitIdleAsync(ct).ConfigureAwait(false);
    }

    // ---- IR A POSICIÓN ----

    /// <summary>
    /// Mueve a una posición de trabajo en mm (ejes null = no se mueven); con
    /// <paramref name="relative"/> los valores son distancias. Si Z sube, sube primero y luego
    /// va en XY; si Z baja, primero XY y al final Z.
    /// </summary>
    public async Task MoveToAsync(double? xMm, double? yMm, double? zMm, bool relative)
    {
        if (!IsConnected) return;
        if (xMm == null && yMm == null && zMm == null) return;
        if (BusyWithJob() || Locked()) return;
        bool ok = await RunAsync(MachineStatus.Jog, async ct =>
        {
            var st = await FreshStatusAsync(ct).ConfigureAwait(false);
            double? tx = xMm is double x ? (relative ? st.Wx + x : x) : null;
            double? ty = yMm is double y ? (relative ? st.Wy + y : y) : null;
            double? tz = zMm is double z ? (relative ? st.Wz + z : z) : null;
            if (tz is double zz && zz > st.Wz)
            {
                await JogToAsync(null, null, tz, ct).ConfigureAwait(false);
                await JogToAsync(tx, ty, null, ct).ConfigureAwait(false);
            }
            else
            {
                await JogToAsync(tx, ty, null, ct).ConfigureAwait(false);
                await JogToAsync(null, null, tz, ct).ConfigureAwait(false);
            }
            await FreshStatusAsync(ct).ConfigureAwait(false);
        }, DiagnosticLanguage.Text("ir a posición", "go to position")).ConfigureAwait(false);
        if (ok)
            RaiseLog((DiagnosticLanguage.English ? $"At X {Xmm:+0.000;-0.000}  Y {Ymm:+0.000;-0.000}  Z {Zmm:+0.000;-0.000} mm." : $"En X {Xmm:+0.000;-0.000}  Y {Ymm:+0.000;-0.000}  Z {Zmm:+0.000;-0.000} mm."));
    }

    // ---- GO ZERO ----

    public async Task GoToZeroAsync()
    {
        if (!IsConnected) return;
        if (BusyWithJob() || Locked()) return;
        bool ok = await RunAsync(MachineStatus.YendoACero, async ct =>
        {
            var st = await FreshStatusAsync(ct).ConfigureAwait(false);
            if (Settings.GoZeroSafeHeightEnabled && st.Wz < Settings.GoZeroSafeHeightMm)
                await JogToAsync(null, null, Settings.GoZeroSafeHeightMm, ct).ConfigureAwait(false);
            await JogToAsync(0, 0, null, ct).ConfigureAwait(false);
            await JogToAsync(null, null, 0, ct).ConfigureAwait(false);
            await FreshStatusAsync(ct).ConfigureAwait(false);
        }, DiagnosticLanguage.Text("ir a cero", "go to zero")).ConfigureAwait(false);
        if (ok) RaiseLog(DiagnosticLanguage.Text("En el cero de trabajo.", "At work zero."));
    }

    // ---- trabajos ----

    public void LoadProgram(string path)
    {
        var program = GCodeProgram.Load(path);
        Program = program;
        Leveling = LevelingMapFile.Load(LevelingMapFile.PathFor(path));
        ApplyLeveling = false;
        _calibMap = null;
        if (Leveling != null)
            RaiseLog((DiagnosticLanguage.English ? $"Saved height map found ({Leveling.OffsetCount} points). " : $"Mapa de alturas guardado encontrado ({Leveling.OffsetCount} puntos). ") +
                     DiagnosticLanguage.Text("Marca \"Aplicar al trabajo\" SOLO si la placa y los ceros son los mismos; si no, recalibra.", "Check \"Apply to job\" ONLY if the board and work zeros are unchanged; otherwise recalibrate."));
        Job?.Discard();
        Job = new GrblJob(this, program);
        RaiseLog((DiagnosticLanguage.English ? $"Loaded {program.Name}: {program.RawLines.Count} lines, " : $"Cargado {program.Name}: {program.RawLines.Count} líneas, ") +
                 (DiagnosticLanguage.English ? $"X {program.MinX:F2}..{program.MaxX:F2} mm, Y {program.MinY:F2}..{program.MaxY:F2} mm, Z min {program.MinZ:F2} mm." : $"X {program.MinX:F2}..{program.MaxX:F2} mm, Y {program.MinY:F2}..{program.MaxY:F2} mm, Z mín {program.MinZ:F2} mm."));
        Changed?.Invoke();
    }

    public void CloseProgram()
    {
        if (Job is { IsRunning: true })
        {
            RaiseWarning(DiagnosticLanguage.Text("Detén el trabajo antes de cerrar el archivo.", "Stop the job before closing the file."));
            return;
        }
        Job?.Discard();
        Job = null;
        Program = null;
        Leveling = null;
        ApplyLeveling = false;
        _calibMap = null;
        Changed?.Invoke();
    }

    public void StartOrResumeJob()
    {
        if (!IsConnected || Job == null) return;
        if (Locked()) return;
        if (Job.IsFinished || Job.IsDead)
            RewindJob();
        if (!Job!.IsStarted)
        {
            if (!TryAcquireActivity()) { RaiseWarning(DiagnosticLanguage.Text("Hay otra operación en curso.", "Another operation is in progress.")); return; }
            Job.Start();
        }
        else
        {
            Job.Resume();
        }
    }

    public void PauseJob() => Job?.RequestPause();

    public void StopJob() => Job?.RequestStop();

    public void RewindJob()
    {
        if (Job == null || Program == null) return;
        if (Job.IsRunning)
        {
            RaiseWarning(DiagnosticLanguage.Text("Detén el trabajo antes de reiniciarlo.", "Stop the job before resetting it."));
            return;
        }
        Job.Discard();
        Job = new GrblJob(this, Program);
        if (IsConnected && Status is MachineStatus.Detenido or MachineStatus.Terminado or MachineStatus.Pausado)
            SetStatus(RestStatus);
        RaiseLog(DiagnosticLanguage.Text("Trabajo reiniciado al principio.", "Job reset to the beginning."));
        Changed?.Invoke();
    }

    /// <summary>Mapa para el trabajo que está por iniciar (null si no hay o no se aplica).</summary>
    internal LevelingMap? MapForJob() => Leveling is { HasOffsets: true } map && ApplyLeveling ? map : null;

    /// <summary>
    /// Detiene el movimiento de forma controlada y vacía la cola de GRBL: pausa (frena con la
    /// rampa de la máquina, sin perder pasos) y, ya quieta, reinicio por software, que además
    /// apaga el husillo. La posición y los ceros se conservan.
    /// </summary>
    internal async Task HoldAndResetAsync()
    {
        var link = _link;
        if (link == null) return;
        link.SendRealtime(GrblLink.FeedHold);
        var start = Environment.TickCount64;
        while (Environment.TickCount64 - start < 1500)
        {
            await Task.Delay(40).ConfigureAwait(false);
            if (_grblState is GrblState.Hold && _grblSubState == 0) break;
            if (_grblState is GrblState.Idle or GrblState.Alarm) break;
        }
        _expectReset = true;
        link.SendRealtime(GrblLink.SoftReset);
        SetSpindleFlag(false);
    }

    // ---- calibración de altura (auto level) ----

    /// <summary>
    /// Calibración de altura con la sonda de GRBL (G38.3), con la misma secuencia que en la
    /// Wegstr: sube 2 mm, va a X0 Y0, toma la referencia (y deja Z0 exactamente en el
    /// contacto), sondea cada punto del mapa en el orden del recorrido subiendo 1 mm (2 mm en
    /// traslados largos) sobre la superficie recién tocada, y termina en X0 Y0 Z2. GRBL
    /// reporta la posición exacta del contacto ([PRB:…]), de donde sale el desnivel.
    /// </summary>
    public async Task AutoLevelAsync()
    {
        if (!IsConnected) { RaiseWarning(DiagnosticLanguage.Text("Conecta la máquina antes de calibrar.", "Connect the machine before calibrating.")); return; }
        if (Program == null)
        {
            RaiseWarning(DiagnosticLanguage.Text("Carga un G-code antes de calibrar: los puntos se sondean sobre sus trayectorias de corte.", "Load G-code before calibrating: points are probed along the cutting paths."));
            return;
        }
        if (Job is { IsStarted: true, IsFinished: false, IsDead: false })
        {
            RaiseWarning(DiagnosticLanguage.Text("Detén y reinicia el trabajo antes de calibrar.", "Stop and reset the job before calibrating."));
            return;
        }
        if (Locked()) return;

        var program = Program;
        var map = ProbePointPlanner.Build(program, Settings);
        if (map.ProbePoints.Count == 0)
        {
            RaiseWarning(DiagnosticLanguage.Text("El programa no tiene movimientos de corte: no hay puntos que sondear.", "The program contains no cutting movements: there are no points to probe."));
            return;
        }

        bool complete = false;
        int done = 0;
        bool ok = await RunAsync(MachineStatus.Calibrando, async ct =>
        {
            Leveling = null;
            ApplyLeveling = false;
            _calibMap = map;
            _calibDone = 0;
            Changed?.Invoke();
            RaiseLog((DiagnosticLanguage.English ? $"Height calibration: {map.ProbePoints.Count} points, spacing {map.RasterMm:F1} mm. " : $"Calibración de altura: {map.ProbePoints.Count} puntos, raster {map.RasterMm:F1} mm. ") +
                     DiagnosticLanguage.Text("La máquina sondeará sobre las trayectorias de corte (pinza de la sonda al cobre).", "The machine will probe along the cutting paths (probe clip attached to copper)."));

            double feed = Math.Clamp(Settings.GrblProbeFeedMmMin, 5, 500);
            double fast = Math.Min(feed * 4, 250);
            double safeNear = Math.Clamp(Settings.AutoLevelSafeZMm, 0.1, 40.0);
            double safeFar = Math.Max(safeNear, 2.0);
            double mmZ = Settings.MmPerStep(Axis.Z);

            await SendAsync("M5", ct).ConfigureAwait(false);
            SetSpindleFlag(false);

            // 1) levantar 2 mm y 2) al origen de trabajo
            await SendAsync("G91 G0 Z2", ct).ConfigureAwait(false);
            await SendAsync("G90 G0 X0 Y0", ct).ConfigureAwait(false);

            // 3) referencia en X0 Y0: bajada rápida para encontrar la placa y otra lenta para medir
            double rough = await ProbeDownAsync(10.0, fast, "X0 Y0", ct).ConfigureAwait(false);
            await SendAsync($"G53 G0 Z{N3(rough + 1.0)}", ct).ConfigureAwait(false);
            double z0 = await ProbeDownAsync(3.0, feed, "X0 Y0", ct).ConfigureAwait(false);
            // Z0 de trabajo exactamente en el punto de contacto
            await SendAsync($"G53 G0 Z{N3(z0)}", ct).ConfigureAwait(false);
            await SendAsync("G10 L20 P0 Z0", ct).ConfigureAwait(false);
            RaiseLog(DiagnosticLanguage.Text("Referencia tomada en X0 Y0; Z0 ajustado al contacto.", "Reference measured at X0 Y0; Z0 set at contact."));

            // 4) sondear cada punto en el orden del recorrido
            double lastZ = z0, lastX = 0, lastY = 0;
            foreach (var p in map.ProbePoints)
            {
                ct.ThrowIfCancellationRequested();
                double x = Settings.MmFromSteps(Axis.X, p.XSteps);
                double y = Settings.MmFromSteps(Axis.Y, p.YSteps);
                double travel = Math.Sqrt((x - lastX) * (x - lastX) + (y - lastY) * (y - lastY));
                double lift = travel >= 10.0 ? safeFar : safeNear;
                await SendAsync($"G53 G0 Z{N3(lastZ + lift)}", ct).ConfigureAwait(false);
                await SendAsync($"G90 G0 X{N3(x)} Y{N3(y)}", ct).ConfigureAwait(false);
                double zi = await ProbeDownAsync(lift + 10.0, feed, $"X{x:F2} Y{y:F2}", ct).ConfigureAwait(false);

                double offMm = zi - z0; // + = superficie más alta que la referencia
                map.SetOffset(p.Cell, (int)Math.Round(offMm / mmZ), p.XSteps, p.YSteps);
                lastZ = zi; lastX = x; lastY = y;
                done++;
                _calibDone = done;
                Changed?.Invoke();
                LevelingProgress?.Invoke(done, map.ProbePoints.Count, offMm);
            }

            // 5) terminar en Z2 (sobre la referencia) y el origen
            await SendAsync("G90 G0 Z2", ct).ConfigureAwait(false);
            await SendAsync("G90 G0 X0 Y0", ct).ConfigureAwait(false);
            await SyncAsync(ct).ConfigureAwait(false);
            await FreshStatusAsync(ct).ConfigureAwait(false);
            complete = true;
        }, DiagnosticLanguage.Text("calibración", "calibration")).ConfigureAwait(false);

        _calibMap = null;
        if (ok && complete)
        {
            Leveling = map;
            ApplyLeveling = true;
            RaiseLog((DiagnosticLanguage.English ? $"Calibration complete: {done} points; surface between {map.MinOffsetMm:+0.000;-0.000} and " : $"Calibración completa: {done} puntos; superficie entre {map.MinOffsetMm:+0.000;-0.000} y ") +
                     (DiagnosticLanguage.English ? $"{map.MaxOffsetMm:+0.000;-0.000} mm relative to X0 Y0. Applied to the job." : $"{map.MaxOffsetMm:+0.000;-0.000} mm respecto a X0 Y0. Se aplicará al trabajo."));
            if (!string.IsNullOrEmpty(program.FilePath))
            {
                try
                {
                    LevelingMapFile.Save(map, LevelingMapFile.PathFor(program.FilePath));
                    RaiseLog((DiagnosticLanguage.English ? $"Map saved to {Path.GetFileName(LevelingMapFile.PathFor(program.FilePath))}." : $"Mapa guardado en {Path.GetFileName(LevelingMapFile.PathFor(program.FilePath))}."));
                }
                catch (Exception ex) { RaiseLog(DiagnosticLanguage.Text("No se pudo guardar el mapa: ", "Could not save the map: ") + ex.Message); }
            }
        }
        else
        {
            RaiseWarning(DiagnosticLanguage.Text("Calibración cancelada; no se aplicará ningún mapa de alturas.", "Calibration cancelled; no height map will be applied."));
            // dejar a GRBL en coordenadas absolutas pase lo que pase
            try
            {
                if (IsConnected && _grblState != GrblState.Alarm)
                    await SendAsync("G90", _estopCts.Token).ConfigureAwait(false);
            }
            catch (Exception) { }
        }
        Changed?.Invoke();
    }

    private static string N3(double v) => v.ToString("0.000", Inv);

    /// <summary>
    /// Baja Z hasta <paramref name="maxDownMm"/> buscando el contacto y devuelve la Z de MÁQUINA
    /// del toque. G38.3 no deja a GRBL en alarma si no hay contacto: lo reporta y aquí se aborta.
    /// </summary>
    private async Task<double> ProbeDownAsync(double maxDownMm, double feed, string donde, CancellationToken ct)
    {
        var link = _link ?? throw new InvalidOperationException(DiagnosticLanguage.Text("Sin conexión.", "Not connected."));
        link.LastProbe = null;
        try
        {
            await SendAsync($"G38.3 G91 Z-{N3(maxDownMm)} F{N(feed)}", ct).ConfigureAwait(false);
        }
        catch (GrblAlarmException ex) when (ex.Code == 4)
        {
            throw new ProbeAbortException((DiagnosticLanguage.English ? $"The probe was already in contact before descending at {donde}: check the clip and cable. " : $"La sonda ya estaba en contacto antes de bajar en {donde}: revisa la pinza y el cable. ") +
                                          DiagnosticLanguage.Text("Pulsa DESBLOQUEAR antes de volver a intentar.", "Click UNLOCK before trying again."));
        }
        await SendAsync("G90", ct).ConfigureAwait(false);
        var prb = link.LastProbe;
        if (prb == null)
            throw new ProbeAbortException(DiagnosticLanguage.Text("GRBL no reportó el resultado del sondeo ([PRB]).", "GRBL did not report the probe result ([PRB])."));
        if (!prb.Value.Success)
            throw new ProbeAbortException((DiagnosticLanguage.English ? $"The probe did not detect the board at {donde} (descended {maxDownMm:F0} mm without contact). " : $"La sonda no detectó la placa en {donde} (bajó {maxDownMm:F0} mm sin contacto). ") +
                                          DiagnosticLanguage.Text("Acerca Z a la superficie y revisa la pinza.", "Move Z closer to the surface and check the clip."));
        return prb.Value.Z;
    }

    // ---- paro de emergencia ----

    public void EmergencyStop()
    {
        RaiseWarning(DiagnosticLanguage.Text("PARO DE EMERGENCIA", "EMERGENCY STOP"));
        StopAllJog();
        var old = _estopCts;
        _estopCts = new CancellationTokenSource();
        old.Cancel();
        old.Dispose();
        Job?.Discard();
        if (Program != null)
            Job = new GrblJob(this, Program);
        _calibMap = null;
        SetSpindleFlag(false);

        var link = _link;
        if (link == null) return;
        // pausa inmediata (la máquina frena sin perder pasos) y enseguida el reinicio, que
        // vacía la cola y apaga el husillo
        link.SendRealtime(GrblLink.FeedHold);
        _ = Task.Run(async () =>
        {
            await Task.Delay(250).ConfigureAwait(false);
            _expectReset = true;
            link.SendRealtime(GrblLink.SoftReset);
            await Task.Delay(300).ConfigureAwait(false);
            if (IsConnected)
                SetStatus(_grblState == GrblState.Alarm ? MachineStatus.Alarma : MachineStatus.Detenido);
        });
    }

    public void Dispose()
    {
        Disconnect();
        _estopCts.Dispose();
        _activity.Dispose();
    }
}
