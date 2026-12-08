using Tostatronic.Cnc.Core;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using Tostatronic.Cnc.Core.GCode;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Motion;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.Core.Machine;

/// <summary>
/// Ejecuta un programa de G-code en GRBL. El programa pasa por el mismo parser que usa la
/// Wegstr (ciclos de taladrado expandidos, comando modal, comentarios fuera) y se vuelve a
/// escribir línea por línea en G-code limpio que GRBL entiende, esperando el "ok" de cada
/// una. Con la calibración de altura activa, cada corte se parte en tramos cortos y a cada
/// uno se le suma el desnivel de la placa en ese punto.
///
/// PAUSA es la pausa de GRBL (feed hold): la máquina frena al instante y sigue con INICIO,
/// pero mientras tanto no acepta movimientos manuales. PARADA frena, vacía la cola y apaga el
/// husillo: el trabajo termina ahí (INICIO lo empieza de nuevo). En un M0 (cambio de
/// herramienta) la máquina queda libre para mover y fijar Z0, y al continuar regresa sola.
/// </summary>
public sealed class GrblJob : IJobInfo
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private readonly GrblController _m;
    private readonly GCodeProgram _program;
    private readonly GCodeStream _stream;
    private readonly Stopwatch _elapsed = new();

    private double _x, _y, _z;            // posición NOMINAL del programa (mm, sin compensación)
    private double _feed;
    private double _sentFeed = double.NaN;
    private string _lastCommand = "";
    private bool _programSpindle;
    private double _programRpm;

    private LevelingMap? _map;
    private double _lastOff;
    private double _segMm = 1.0;

    private volatile bool _holdPaused;
    private volatile bool _stopRequested;
    private volatile bool _discarded;
    private volatile TaskCompletionSource? _resumeSignal;
    private Task? _task;
    private bool _holdsActivity;

    public GrblJob(GrblController m, GCodeProgram program)
    {
        _m = m;
        _program = program;
        _stream = new GCodeStream(program);
        _feed = m.Settings.GrblDefaultFeedMmMin;
    }

    public GCodeProgram Program => _program;
    public bool IsStarted => _task != null;
    public bool IsRunning => _task is { IsCompleted: false };
    public bool IsFinished { get; private set; }
    /// <summary>El trabajo se detuvo o falló: ya no se puede reanudar, solo reiniciar.</summary>
    public bool IsDead { get; private set; }

    public int CurrentSourceLine { get; private set; }
    public string CurrentLineText { get; private set; } = "";
    public double ProgressPercent =>
        _stream.ParsedCount == 0 ? 0 : Math.Min(100.0, 100.0 * _stream.ParsedPosition / _stream.ParsedCount);
    public TimeSpan Elapsed => _elapsed.Elapsed;
    public string? WaitMessage { get; private set; }

    /// <summary>Líneas enviadas a GRBL (para diagnóstico y pruebas).</summary>
    public int SentLines { get; private set; }

    internal void Start()
    {
        // el que llama ya adquirió la actividad del controlador
        _holdsActivity = true;
        _map = _m.MapForJob();
        if (_map != null)
            _segMm = Math.Clamp(_map.RasterMm / 2.0, 0.5, 1.0);
        _task = Task.Run(() => RunAsync(_m.EstopToken));
    }

    public void RequestPause()
    {
        if (!IsRunning || _holdPaused || _resumeSignal != null) return;
        if (_m.Status != MachineStatus.Ejecutando) return;
        _holdPaused = true;
        _elapsed.Stop();
        _m.Link?.SendRealtime(GrblLink.FeedHold);
        _m.SetStatus(MachineStatus.Pausado);
        _m.RaiseLog(DiagnosticLanguage.Text("Trabajo en pausa (el husillo sigue encendido). INICIO continúa; PARADA lo termina.", "Job paused (spindle remains on). START resumes; STOP ends the job."));
    }

    public void Resume()
    {
        var signal = _resumeSignal;
        if (signal != null)
        {
            signal.TrySetResult();
            return;
        }
        if (_holdPaused)
        {
            _holdPaused = false;
            _m.Link?.SendRealtime(GrblLink.CycleStart);
            _elapsed.Start();
            _m.SetStatus(MachineStatus.Ejecutando);
        }
    }

    public void RequestStop()
    {
        if (!IsRunning || _stopRequested) return;
        _stopRequested = true;
        var signal = _resumeSignal;
        if (signal != null)
        {
            // esperando el cambio de herramienta: la máquina ya está quieta y con el husillo apagado
            signal.TrySetCanceled();
            return;
        }
        _ = _m.HoldAndResetAsync();
    }

    internal void Discard()
    {
        _discarded = true;
        _resumeSignal?.TrySetCanceled();
    }

    private Task SendAsync(string line, CancellationToken ct)
    {
        if (_stopRequested || _discarded) throw new OperationCanceledException();
        SentLines++;
        return _m.SendAsync(line, ct);
    }

    private static string N(double v) => v.ToString("0.000", Inv);
    private static string F(double v) => v.ToString("0.###", Inv);

    private async Task RunAsync(CancellationToken estop)
    {
        _m.SetStatus(MachineStatus.Ejecutando);
        _elapsed.Start();
        try
        {
            await SendAsync("G21 G90 G94 G17", estop).ConfigureAwait(false);
            await _m.SyncAsync(estop).ConfigureAwait(false);
            var st = await _m.FreshStatusAsync(estop).ConfigureAwait(false);
            _x = st.Wx; _y = st.Wy; _z = st.Wz;

            if (_map != null)
                _m.RaiseLog((DiagnosticLanguage.English ? $"Height calibration applied to job ({_map.OffsetCount} points, {_segMm:0.#} mm segments)." : $"Calibración de altura aplicada al trabajo ({_map.OffsetCount} puntos, tramos de {_segMm:0.#} mm)."));
            if (_m.Settings.AutoSpindle)
                await SpindleOnAsync(_m.DefaultSpindleRpm, spinUp: true, estop).ConfigureAwait(false);

            while (true)
            {
                estop.ThrowIfCancellationRequested();
                if (_discarded || _stopRequested) throw new OperationCanceledException();

                var line = _stream.Next();
                if (line == null)
                    break;

                CurrentSourceLine = line.SourceIndex + 1;
                if (line.Raw.Length > 0) CurrentLineText = line.Raw;

                if (!await ExecuteLineAsync(line, estop).ConfigureAwait(false))
                    break;
            }

            await _m.SyncAsync(estop).ConfigureAwait(false);
            await SendAsync("M5", estop).ConfigureAwait(false);
            _m.SetSpindleFlag(false);
            await _m.FreshStatusAsync(estop).ConfigureAwait(false);
            _elapsed.Stop();
            IsFinished = true;
            _m.SetStatus(MachineStatus.Terminado);
            _m.RaiseLog(DiagnosticLanguage.Text("Trabajo terminado.", "Job finished."));
        }
        catch (OperationCanceledException)
        {
            if (!_discarded)
            {
                _m.SetStatus(MachineStatus.Detenido);
                _m.RaiseLog(DiagnosticLanguage.Text("Trabajo detenido. INICIO lo empieza desde el principio.", "Job stopped. START begins from the beginning."));
            }
        }
        catch (GrblResetException)
        {
            _m.SetStatus(MachineStatus.Detenido);
            if (_stopRequested)
                _m.RaiseLog(DiagnosticLanguage.Text("Trabajo detenido (cola de GRBL vaciada, husillo apagado). INICIO lo empieza desde el principio.", "Job stopped (GRBL queue cleared, spindle off). START begins from the beginning."));
            else
                _m.RaiseWarning(DiagnosticLanguage.Text("GRBL se reinició a medio trabajo; el trabajo se detuvo. Revisa los ceros antes de repetirlo.", "GRBL reset during the job; the job stopped. Check the work zeros before repeating it."));
        }
        catch (GrblErrorException ex)
        {
            _m.RaiseWarning((DiagnosticLanguage.English ? $"Line {CurrentSourceLine}: {ex.Message} The job stopped." : $"Línea {CurrentSourceLine}: {ex.Message} El trabajo se detuvo."));
            _stopRequested = true;
            await _m.HoldAndResetAsync().ConfigureAwait(false);
            _m.SetStatus(MachineStatus.Detenido);
        }
        catch (GrblAlarmException)
        {
            // el aviso con la causa ya lo dio el controlador
            _m.SetSpindleFlag(false);
            _m.SetStatus(MachineStatus.Alarma);
        }
        catch (MachineTimeoutException)
        {
            _m.SetStatus(MachineStatus.Detenido);
            _m.RaiseWarning(DiagnosticLanguage.Text("GRBL dejó de responder a medio trabajo. La máquina termina lo poco que tenía en cola y se detiene; ", "GRBL stopped responding during the job. The machine finishes its remaining queued moves and stops; ") +
                            DiagnosticLanguage.Text("revisa el cable USB. Si hace falta, usa el paro de la propia máquina.", "check the USB cable. If necessary, use the physical stop on the machine."));
        }
        catch (Exception ex)
        {
            _m.SetStatus(MachineStatus.Detenido);
            _m.RaiseWarning(DiagnosticLanguage.Text("Error en el trabajo: ", "Job error: ") + ex.Message);
            _stopRequested = true;
            await _m.HoldAndResetAsync().ConfigureAwait(false);
        }
        finally
        {
            _elapsed.Stop();
            _holdPaused = false;
            IsDead = !IsFinished;
            if (_holdsActivity)
            {
                _holdsActivity = false;
                _m.ReleaseActivity();
            }
            _m.RaiseChanged();
        }
    }

    private async Task SpindleOnAsync(double rpm, bool spinUp, CancellationToken ct)
    {
        _programSpindle = true;
        _programRpm = rpm;
        await SendAsync($"M3 S{F(rpm)}", ct).ConfigureAwait(false);
        _m.SetSpindleFlag(true);
        if (spinUp && _m.Settings.GrblSpindleSpinUpS > 0)
            await SendAsync($"G4 P{F(_m.Settings.GrblSpindleSpinUpS)}", ct).ConfigureAwait(false);
    }

    /// <summary>Devuelve false cuando el programa termina (M2/M30).</summary>
    private async Task<bool> ExecuteLineAsync(GCodeLine line, CancellationToken ct)
    {
        if (line.F is double f && f > 0)
            _feed = f;

        switch (line.Command)
        {
            case "G00":
            case "G01":
            {
                bool rapid = line.Command == "G00";
                if (line.X == null && line.Y == null && line.Z == null)
                    break; // solo F: ya quedó anotado
                double tx = line.X ?? _x, ty = line.Y ?? _y, tz = line.Z ?? _z;
                if (_map != null)
                {
                    await LeveledLinearAsync(rapid, tx, ty, tz, ct).ConfigureAwait(false);
                }
                else
                {
                    var sb = new StringBuilder(rapid ? "G0" : "G1");
                    if (line.X is double x) sb.Append(" X").Append(N(x));
                    if (line.Y is double y) sb.Append(" Y").Append(N(y));
                    if (line.Z is double z) sb.Append(" Z").Append(N(z));
                    if (!rapid) AppendFeed(sb);
                    await SendAsync(sb.ToString(), ct).ConfigureAwait(false);
                }
                _x = tx; _y = ty; _z = tz;
                break;
            }
            case "G02":
            case "G03":
            {
                double tx = line.X ?? _x, ty = line.Y ?? _y, tz = line.Z ?? _z;
                bool cw = line.Command == "G02";
                if (_map != null)
                {
                    // con compensación de altura el arco se manda como tramos rectos
                    var points = ArcTessellator.Tessellate(_x, _y, tx, ty, line.I!.Value, line.J!.Value, cw).ToList();
                    double z0 = _z;
                    for (int k = 0; k < points.Count; k++)
                    {
                        double zk = z0 + (tz - z0) * (k + 1) / points.Count;
                        await LeveledLinearAsync(false, points[k].X, points[k].Y, zk, ct).ConfigureAwait(false);
                        _x = points[k].X; _y = points[k].Y; _z = zk;
                    }
                }
                else
                {
                    var sb = new StringBuilder(cw ? "G2" : "G3");
                    sb.Append(" X").Append(N(tx)).Append(" Y").Append(N(ty));
                    if (Math.Abs(tz - _z) > 1e-9) sb.Append(" Z").Append(N(tz));
                    sb.Append(" I").Append(N(line.I!.Value)).Append(" J").Append(N(line.J!.Value));
                    AppendFeed(sb);
                    await SendAsync(sb.ToString(), ct).ConfigureAwait(false);
                }
                _x = tx; _y = ty; _z = tz;
                break;
            }
            case "G04":
            {
                double seconds = line.P ?? 0;
                if (seconds > 0)
                {
                    _m.RaiseLog((DiagnosticLanguage.English ? $"G4 dwell of {seconds:F1} s." : $"Pausa G4 de {seconds:F1} s."));
                    await SendAsync($"G4 P{F(seconds)}", ct).ConfigureAwait(false);
                }
                break;
            }
            case "M03":
            case "M04":
                await SpindleOnAsync(line.S is double s && s > 0 ? s : _m.DefaultSpindleRpm, spinUp: false, ct).ConfigureAwait(false);
                break;
            case "M05":
                _programSpindle = false;
                await SendAsync("M5", ct).ConfigureAwait(false);
                await _m.SyncAsync(ct).ConfigureAwait(false);
                _m.SetSpindleFlag(false);
                break;
            case "M00":
            {
                string msg = _lastCommand == "M06"
                    ? DiagnosticLanguage.Text("Cambia la herramienta y presiona INICIO para continuar.", "Change the tool and press START to continue.")
                    : DiagnosticLanguage.Text("Paro del programa (M0). Presiona INICIO para continuar.", "Program stop (M0). Press START to continue.");
                await ToolWaitAsync(msg, ct).ConfigureAwait(false);
                break;
            }
            case "M06":
                break; // el aviso lo da el M0 que sigue
            case "M47":
                await _m.SyncAsync(ct).ConfigureAwait(false);
                _stream.Rewind();
                _m.RaiseLog(DiagnosticLanguage.Text("M47: el programa vuelve a empezar.", "M47: the program restarts."));
                break;
            case "M02":
            case "M30":
                return false;
            default:
                if (line.Command.Length > 0)
                    _m.RaiseLog((DiagnosticLanguage.English ? $"Unsupported command ignored: {line.Command} (line {line.SourceIndex + 1})." : $"Código no soportado, se ignora: {line.Command} (línea {line.SourceIndex + 1})."));
                break;
        }

        if (line.Command.Length > 0)
            _lastCommand = line.Command;
        return true;
    }

    private void AppendFeed(StringBuilder sb)
    {
        if (_feed == _sentFeed) return;
        sb.Append(" F").Append(F(_feed));
        _sentFeed = _feed;
    }

    /// <summary>Desnivel de la placa en (x, y), en mm; fuera del área sondeada se conserva el último.</summary>
    private double Offset(double x, double y)
    {
        var s = _m.Settings;
        if (_map!.TryInterpolate(s.StepsFromMm(Axis.X, x), s.StepsFromMm(Axis.Y, y), out int steps))
            _lastOff = steps * _map.MmPerStepZ;
        return _lastOff;
    }

    /// <summary>
    /// Movimiento recto con compensación de altura desde la posición nominal actual: los cortes
    /// se parten en tramos de <see cref="_segMm"/> y cada uno termina en su Z nominal más el
    /// desnivel local; los rápidos solo se compensan en su punto final.
    /// </summary>
    private async Task LeveledLinearAsync(bool rapid, double tx, double ty, double tz, CancellationToken ct)
    {
        double dx = tx - _x, dy = ty - _y, dz = tz - _z;
        double len = Math.Sqrt(dx * dx + dy * dy);
        int n = rapid ? 1 : Math.Max(1, (int)Math.Ceiling(len / _segMm));
        for (int k = 1; k <= n; k++)
        {
            double t = (double)k / n;
            double x = _x + dx * t, y = _y + dy * t, z = _z + dz * t;
            var sb = new StringBuilder(rapid ? "G0" : "G1");
            sb.Append(" X").Append(N(x)).Append(" Y").Append(N(y)).Append(" Z").Append(N(z + Offset(x, y)));
            if (!rapid) AppendFeed(sb);
            await SendAsync(sb.ToString(), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Paro del programa (M0, cambio de herramienta): espera a que la máquina termine, apaga el
    /// husillo y suelta la actividad para permitir jog, IR A POSICIÓN y fijar ceros. Con INICIO
    /// regresa a la posición de trabajo donde se quedó, enciende el husillo y continúa.
    /// </summary>
    private async Task ToolWaitAsync(string message, CancellationToken ct)
    {
        await _m.SyncAsync(ct).ConfigureAwait(false);
        await SendAsync("M5", ct).ConfigureAwait(false);
        await _m.SyncAsync(ct).ConfigureAwait(false);
        _m.SetSpindleFlag(false);
        var at = await _m.FreshStatusAsync(ct).ConfigureAwait(false);

        _elapsed.Stop();
        WaitMessage = message;
        _m.SetStatus(MachineStatus.EsperandoHerramienta);
        _m.RaiseWarning(message);

        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _resumeSignal = signal;
        _holdsActivity = false;
        _m.ReleaseActivity();
        try
        {
            await signal.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _resumeSignal = null;
            WaitMessage = null;
        }
        await _m.AcquireActivityAsync(ct).ConfigureAwait(false);
        _holdsActivity = true;
        if (_discarded || _stopRequested) throw new OperationCanceledException();

        await SendAsync("G90", ct).ConfigureAwait(false);
        var now = await _m.FreshStatusAsync(ct).ConfigureAwait(false);
        bool moved = Math.Abs(now.Wx - at.Wx) > 0.002 || Math.Abs(now.Wy - at.Wy) > 0.002 || Math.Abs(now.Wz - at.Wz) > 0.002;
        if (moved)
        {
            _m.SetStatus(MachineStatus.Regresando);
            if (now.Wz < at.Wz)
            {
                // está más abajo: primero subir, luego trasladarse
                await SendAsync($"G0 Z{N(at.Wz)}", ct).ConfigureAwait(false);
                await SendAsync($"G0 X{N(at.Wx)} Y{N(at.Wy)}", ct).ConfigureAwait(false);
            }
            else
            {
                await SendAsync($"G0 X{N(at.Wx)} Y{N(at.Wy)}", ct).ConfigureAwait(false);
                await SendAsync($"G0 Z{N(at.Wz)}", ct).ConfigureAwait(false);
            }
            await _m.SyncAsync(ct).ConfigureAwait(false);
        }

        _m.SetStatus(MachineStatus.Ejecutando);
        if (_programSpindle)
            await SpindleOnAsync(_programRpm, spinUp: true, ct).ConfigureAwait(false);
        _elapsed.Start();
    }
}
