using Tostatronic.Cnc.Core.Config;
using Tostatronic.Cnc.Core.GCode;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.Core.Machine;

/// <summary>Lo que la interfaz necesita saber del trabajo en curso, sin importar la máquina.</summary>
public interface IJobInfo
{
    GCodeProgram Program { get; }
    bool IsStarted { get; }
    bool IsRunning { get; }
    bool IsFinished { get; }
    int CurrentSourceLine { get; }
    string CurrentLineText { get; }
    double ProgressPercent { get; }
    TimeSpan Elapsed { get; }
}

/// <summary>
/// Operaciones de máquina que usa la ventana principal. La implementan
/// <see cref="MachineController"/> (Wegstr) y <see cref="GrblController"/> (GRBL 1.1).
/// </summary>
public interface IMachineController : IDisposable
{
    MachineKind Kind { get; }
    MachineSettings Settings { get; }

    /// <summary>Posición de trabajo en mm.</summary>
    double Xmm { get; }
    double Ymm { get; }
    double Zmm { get; }

    bool SpindleOn { get; }
    int SpeedPercent { get; set; }
    MachineStatus Status { get; }
    bool IsConnected { get; }
    bool SimulationMode { get; set; }
    bool ProbeLatch { get; }

    GCodeProgram? Program { get; }
    IJobInfo? Job { get; }

    LevelingMap? Leveling { get; }
    bool HasPausedCalibration { get; }
    LevelingMap? CalibrationMap { get; }
    int CalibrationDone { get; }
    bool ApplyLeveling { get; set; }

    /// <summary>(puntos sondeados, total, desnivel del último punto en mm).</summary>
    event Action<int, int, double>? LevelingProgress;
    event Action? Changed;
    event Action<string>? Log;
    event Action<string>? Warning;
    /// <summary>(datos, esSalida). Wegstr: bytes del paquete; GRBL: la línea en ASCII.</summary>
    event Action<byte[], bool>? RawTraffic;

    Task<bool> ConnectAsync(string? portName = null);
    Task<string?> SearchPortsAsync();
    void Disconnect();

    void ZeroAxis(Axis axis);
    void ZeroAll();
    Task SetSpindleAsync(bool on);

    void StartJog(Axis axis, int direction);
    void StopJog(Axis axis);
    void StopAllJog();
    Task JogStepAsync(Axis axis, int direction, double mm);
    Task MoveToAsync(double? xMm, double? yMm, double? zMm, bool relative);
    Task GoToZeroAsync();

    void LoadProgram(string path);
    void CloseProgram();
    void StartOrResumeJob();
    void PauseJob();
    void StopJob();
    void RewindJob();

    Task AutoLevelAsync();
    void EmergencyStop();

    /// <summary>La máquina acepta comandos de texto desde la consola (GRBL: $$, $H, $X, G-code).</summary>
    bool SupportsConsoleCommands { get; }
    /// <summary>Quita el bloqueo de alarma (GRBL: $X). Sin efecto en Wegstr.</summary>
    Task UnlockAsync();
    Task SendConsoleCommandAsync(string command);
}

public static class MachineFactory
{
    /// <summary>Crea el controlador que corresponde a <see cref="MachineSettings.MachineKind"/>.</summary>
    public static IMachineController Create(MachineSettings settings) => settings.MachineKind switch
    {
        MachineKind.Grbl => new GrblController(settings),
        _ => new MachineController(settings),
    };
}
