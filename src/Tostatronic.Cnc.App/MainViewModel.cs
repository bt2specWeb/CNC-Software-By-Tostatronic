using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tostatronic.Cnc.Core.Config;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Machine;
using Tostatronic.Cnc.Core.Motion;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.App;

public partial class MainViewModel : ObservableObject
{
    /// <summary>Controlador de la máquina seleccionada (Wegstr o GRBL); cambia con <see cref="MachineKindIndex"/>.</summary>
    public IMachineController Machine { get; private set; }

    /// <summary>Tipos de máquina del selector, en el orden de <see cref="MachineKind"/>.</summary>
    public string[] MachineKinds { get; } = { "Wegstr", Ui.Text("GRBL 1.1 (genérica)", "GRBL 1.1 (generic)") };
    [ObservableProperty] private int machineKindIndex;
    /// <summary>La máquina es un GRBL: se muestran el desbloqueo y la línea de comandos.</summary>
    [ObservableProperty] private bool isGrbl;
    [ObservableProperty] private string consoleCommand = "";

    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly DispatcherTimer _uiTimer;

    public ObservableCollection<string> Ports { get; } = new();
    public ObservableCollection<string> ConsoleLines { get; } = new();

    [ObservableProperty] private string? selectedPort;
    [ObservableProperty] private bool simulationMode;
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private string statusText = Ui.Text("sin conexión", "disconnected");
    [ObservableProperty] private string connectText = Ui.Text("Conectar", "Connect");
    [ObservableProperty] private string xText = "+0.000";
    [ObservableProperty] private string yText = "+0.000";
    [ObservableProperty] private string zText = "+0.000";
    [ObservableProperty] private bool spindleOn;
    [ObservableProperty] private double speedPercent = 100;
    [ObservableProperty] private string speedText = "100 %";
    [ObservableProperty] private string fileName = Ui.Text("(sin archivo)", "(no file)");
    [ObservableProperty] private string fileInfo = "";
    [ObservableProperty] private double progress;
    [ObservableProperty] private string progressText = "";
    [ObservableProperty] private string currentLineText = "";
    [ObservableProperty] private string elapsedText = "00:00:00";
    [ObservableProperty] private bool detailedLog;
    [ObservableProperty] private string lastWarning = "";
    [ObservableProperty] private bool probeLatch;
    [ObservableProperty] private string levelingText = Ui.Text("sin calibrar", "not calibrated");
    [ObservableProperty] private bool applyLeveling;
    [ObservableProperty] private bool isCalibrating;
    [ObservableProperty] private string autoLevelText = Ui.Text("📐 CALIBRAR ALTURA", "📐 CALIBRATE HEIGHT");

    [ObservableProperty] private double autoLevelRasterMm;
    [ObservableProperty] private bool canChangeRaster = true;
    [ObservableProperty] private string probeEstimateText = "";

    /// <summary>Separaciones entre puntos de sondeo que ofrece la ventana (mm).</summary>
    public ObservableCollection<double> RasterOptions { get; } = new() { 1, 2, 3, 4, 5 };

    /// <summary>Se cargó (o cambió) el programa: la vista en vivo debe reconstruir la trayectoria.</summary>
    public event Action? ProgramChanged;

    /// <summary>Paso del jog en mm; null = jog continuo.</summary>
    public double? JogStepMm { get; set; }

    public MainViewModel()
    {
        var settings = MachineSettings.Load();
        Machine = MachineFactory.Create(settings);
        machineKindIndex = (int)Machine.Kind;
        isGrbl = Machine.Kind == MachineKind.Grbl;
        // sin pasar por el setter: no hay que volver a guardar el ajuste que se acaba de leer
        autoLevelRasterMm = Machine.Settings.AutoLevelRasterMm;
        if (!RasterOptions.Contains(autoLevelRasterMm))
        {
            int at = 0;
            while (at < RasterOptions.Count && RasterOptions[at] < autoLevelRasterMm) at++;
            RasterOptions.Insert(at, autoLevelRasterMm);
        }

        Attach(Machine);

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) => RefreshJobInfo();
        _uiTimer.Start();

        RefreshPorts();
        SimulationMode = Ports.Count == 0;
    }

    // ---- máquina seleccionada ----

    private void OnMachineChanged() => _dispatcher.BeginInvoke(RefreshFromMachine);
    private void OnMachineLog(string msg) => AddConsole(msg);
    private void OnMachineWarning(string msg)
    {
        AddConsole("⚠ " + msg);
        _dispatcher.BeginInvoke(() => LastWarning = msg);
    }
    private void OnMachineTraffic(byte[] data, bool outgoing)
    {
        if (!DetailedLog) return;
        // Wegstr habla en binario; GRBL en texto
        string text = Machine.Kind == MachineKind.Grbl
            ? System.Text.Encoding.ASCII.GetString(data)
            : BitConverter.ToString(data);
        AddConsole((outgoing ? "TX " : "RX ") + text);
    }
    private void OnLevelingProgress(int done, int total, double mm) => _dispatcher.BeginInvoke(() =>
        LevelingText = (Ui.English ? $"probing {done}/{total} · {mm:+0.000;-0.000} mm" : $"sondeo {done}/{total} · {mm:+0.000;-0.000} mm"));

    private void Attach(IMachineController m)
    {
        m.Changed += OnMachineChanged;
        m.Log += OnMachineLog;
        m.Warning += OnMachineWarning;
        m.RawTraffic += OnMachineTraffic;
        m.LevelingProgress += OnLevelingProgress;
    }

    private void Detach(IMachineController m)
    {
        m.Changed -= OnMachineChanged;
        m.Log -= OnMachineLog;
        m.Warning -= OnMachineWarning;
        m.RawTraffic -= OnMachineTraffic;
        m.LevelingProgress -= OnLevelingProgress;
    }

    /// <summary>Cambia de máquina (solo desconectado): conserva los ajustes y el G-code cargado.</summary>
    partial void OnMachineKindIndexChanged(int value)
    {
        var kind = value == (int)MachineKind.Grbl ? MachineKind.Grbl : MachineKind.Wegstr;
        if (kind == Machine.Kind) return;
        if (Machine.IsConnected)
        {
            // no debería pasar (el selector se deshabilita conectado); se regresa al valor real
            _dispatcher.BeginInvoke(() => MachineKindIndex = (int)Machine.Kind);
            return;
        }

        var old = Machine;
        var settings = old.Settings;
        string? path = old.Program?.FilePath;
        Detach(old);
        old.Dispose();

        settings.MachineKind = kind;
        try { settings.Save(); }
        catch (Exception ex) { AddConsole(Ui.Text("⚠ No se pudo guardar el ajuste: ", "⚠ Could not save the setting: ") + ex.Message); }

        Machine = MachineFactory.Create(settings);
        Attach(Machine);
        Machine.SimulationMode = SimulationMode;
        Machine.SpeedPercent = (int)Math.Clamp(SpeedPercent, 10, 100);
        IsGrbl = kind == MachineKind.Grbl;
        OnPropertyChanged(nameof(Machine));
        AddConsole(kind == MachineKind.Grbl
            ? (Ui.English ? $"Machine: generic CNC with GRBL 1.1 ({settings.GrblBaudRate} baud)." : $"Máquina: CNC genérica con GRBL 1.1 ({settings.GrblBaudRate} baudios).")
            : Ui.Text("Máquina: Wegstr.", "Machine: Wegstr."));

        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            LoadProgramFromPath(path);
        else
        {
            FileName = Ui.Text("(sin archivo)", "(no file)");
            FileInfo = "";
            UpdateProbeEstimate();
            ProgramChanged?.Invoke();
        }
        RefreshFromMachine();
    }

    [RelayCommand] private async Task UnlockAsync() => await Machine.UnlockAsync();

    /// <summary>Manda a GRBL lo escrito en la línea de comandos de la consola ($$, $H, G-code…).</summary>
    [RelayCommand]
    private async Task SendConsoleAsync()
    {
        string cmd = ConsoleCommand.Trim();
        if (cmd.Length == 0) return;
        if (!Machine.IsConnected)
        {
            LastWarning = Ui.Text("Conecta la máquina antes de mandar comandos.", "Connect the machine before sending commands.");
            return;
        }
        ConsoleCommand = "";
        AddConsole("» " + cmd);
        await Machine.SendConsoleCommandAsync(cmd);
    }

    partial void OnSpeedPercentChanged(double value)
    {
        int pct = (int)Math.Clamp(value, 10, 100);
        Machine.SpeedPercent = pct;
        SpeedText = $"{pct} %";
    }

    partial void OnSimulationModeChanged(bool value) => Machine.SimulationMode = value;

    partial void OnApplyLevelingChanged(bool value) => Machine.ApplyLeveling = value;

    partial void OnAutoLevelRasterMmChanged(double value)
    {
        if (value <= 0) return;
        Machine.Settings.AutoLevelRasterMm = value;
        try { Machine.Settings.Save(); }
        catch (Exception ex) { AddConsole(Ui.Text("⚠ No se pudo guardar el ajuste: ", "⚠ Could not save the setting: ") + ex.Message); }
        UpdateProbeEstimate();
    }

    /// <summary>Cuántos puntos sondeará la calibración con la separación elegida y cuánto tardará.</summary>
    private void UpdateProbeEstimate()
    {
        var program = Machine.Program;
        if (program == null) { ProbeEstimateText = ""; return; }
        try
        {
            int n = ProbePointPlanner.Build(program, Machine.Settings).ProbePoints.Count;
            if (n == 0) { ProbeEstimateText = Ui.Text("sin cortes que sondear", "no cuts to probe"); return; }
            // Wegstr: 1.15–1.55 s por punto, medido con su software (2026-10-21).
            // GRBL: depende del avance de sondeo; con 60 mm/min y 1 mm de subida, 2.5–4 s.
            bool grbl = Machine.Kind == MachineKind.Grbl;
            int lo = Math.Max(1, (int)Math.Round(n * (grbl ? 2.5 : 1.15) / 60));
            int hi = Math.Max(lo, (int)Math.Ceiling(n * (grbl ? 4.0 : 1.55) / 60));
            ProbeEstimateText = lo == hi ? (Ui.English ? $"{n} points · ≈ {lo} min" : $"{n} puntos · ≈ {lo} min") : (Ui.English ? $"{n} points · ≈ {lo}–{hi} min" : $"{n} puntos · ≈ {lo}–{hi} min");
        }
        catch (Exception)
        {
            ProbeEstimateText = "";
        }
    }

    private void AddConsole(string msg)
    {
        _dispatcher.BeginInvoke(() =>
        {
            ConsoleLines.Add($"[{DateTime.Now:HH:mm:ss}] {msg}");
            while (ConsoleLines.Count > 500)
                ConsoleLines.RemoveAt(0);
            ConsoleScrollRequested?.Invoke();
        });
    }

    public event Action? ConsoleScrollRequested;

    private void RefreshFromMachine()
    {
        IsConnected = Machine.IsConnected;
        ConnectText = IsConnected ? Ui.Text("Desconectar", "Disconnect") : Ui.Text("Conectar", "Connect");
        StatusText = Ui.Status(Machine.Status) + (Machine.SimulationMode && IsConnected ? Ui.Text("  ·  SIMULACIÓN", "  ·  SIMULATION") : "");
        XText = Machine.Xmm.ToString("+0.000;-0.000");
        YText = Machine.Ymm.ToString("+0.000;-0.000");
        ZText = Machine.Zmm.ToString("+0.000;-0.000");
        SpindleOn = Machine.SpindleOn;
        ProbeLatch = Machine.ProbeLatch;
        IsCalibrating = Machine.Status == MachineStatus.Calibrando;
        // la calibración en curso o pausada ya tiene su rejilla: no se cambia a medias
        CanChangeRaster = !IsCalibrating && !Machine.HasPausedCalibration;
        AutoLevelText = Machine.HasPausedCalibration ? Ui.Text("📐 CONTINUAR CALIBRACIÓN", "📐 CONTINUE CALIBRATION") : Ui.Text("📐 CALIBRAR ALTURA", "📐 CALIBRATE HEIGHT");
        ApplyLeveling = Machine.ApplyLeveling;
        if (!IsCalibrating)
            LevelingText = Machine.Leveling is { HasOffsets: true } lv
                ? (Ui.English ? $"{lv.OffsetCount} points · {lv.MinOffsetMm:+0.000;-0.000} … {lv.MaxOffsetMm:+0.000;-0.000} mm" : $"{lv.OffsetCount} puntos · {lv.MinOffsetMm:+0.000;-0.000} … {lv.MaxOffsetMm:+0.000;-0.000} mm")
                : Ui.Text("sin calibrar", "not calibrated");
        RefreshJobInfo();
    }

    private void RefreshJobInfo()
    {
        var job = Machine.Job;
        if (job == null)
        {
            Progress = 0;
            ProgressText = "";
            CurrentLineText = "";
            ElapsedText = "00:00:00";
            return;
        }
        Progress = job.ProgressPercent;
        ProgressText = $"{job.ProgressPercent:F0} %";
        CurrentLineText = job.CurrentSourceLine > 0
            ? (Ui.English ? $"Line {job.CurrentSourceLine}: {job.CurrentLineText}" : $"Línea {job.CurrentSourceLine}: {job.CurrentLineText}")
            : "";
        ElapsedText = job.Elapsed.ToString(@"hh\:mm\:ss");
    }

    [RelayCommand]
    private void RefreshPorts()
    {
        var names = SerialPortLink.GetPortNames();
        Ports.Clear();
        foreach (var n in names) Ports.Add(n);
        if (SelectedPort == null || !Ports.Contains(SelectedPort))
            SelectedPort = Ports.FirstOrDefault();
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        if (SimulationMode)
        {
            AddConsole(Ui.Text("Modo simulación activo: no hace falta buscar, solo Conectar.", "Simulation mode active: no need to search, just Connect."));
            return;
        }
        RefreshPorts();
        var found = await Machine.SearchPortsAsync();
        if (found != null)
        {
            if (!Ports.Contains(found)) Ports.Add(found);
            SelectedPort = found;
        }
    }

    [RelayCommand]
    private async Task ConnectAsync()
    {
        if (Machine.IsConnected)
        {
            Machine.Disconnect();
            return;
        }
        await Machine.ConnectAsync(SelectedPort);
    }

    [RelayCommand]
    private void Load()
    {
        var dlg = new OpenFileDialog
        {
            Title = Ui.Text("Cargar G-code", "Load G-code"),
            Filter = Ui.Text("G-code (*.nc;*.gcode;*.ngc;*.tap;*.txt)|*.nc;*.gcode;*.ngc;*.tap;*.txt|Todos (*.*)|*.*", "G-code (*.nc;*.gcode;*.ngc;*.tap;*.txt)|*.nc;*.gcode;*.ngc;*.tap;*.txt|All files (*.*)|*.*"),
        };
        if (dlg.ShowDialog() != true) return;
        LoadProgramFromPath(dlg.FileName);
    }

    /// <summary>Carga un .nc en la máquina (lo usan el diálogo y la ventana de Gerber).</summary>
    public void LoadProgramFromPath(string path)
    {
        try
        {
            Machine.LoadProgram(path);
            FileName = Path.GetFileName(path);
            var p = Machine.Program!;
            FileInfo = (Ui.English ? $"{p.RawLines.Count} lines · X {p.MinX:F1}…{p.MaxX:F1} · Y {p.MinY:F1}…{p.MaxY:F1} · Z min {p.MinZ:F2} mm" : $"{p.RawLines.Count} líneas · X {p.MinX:F1}…{p.MaxX:F1} · Y {p.MinY:F1}…{p.MaxY:F1} · Z mín {p.MinZ:F2} mm");
            UpdateProbeEstimate();
            ProgramChanged?.Invoke();
        }
        catch (Exception ex)
        {
            LastWarning = ex.Message;
            AddConsole("⚠ " + ex.Message);
        }
    }

    [RelayCommand] private async Task AutoLevelAsync() => await Machine.AutoLevelAsync();
    [RelayCommand] private void Start() => Machine.StartOrResumeJob();
    [RelayCommand] private void Pause() => Machine.PauseJob();
    [RelayCommand] private void StopJob() => Machine.StopJob();
    [RelayCommand] private void Rewind() => Machine.RewindJob();
    [RelayCommand] private async Task GoZeroAsync() => await Machine.GoToZeroAsync();
    [RelayCommand] private async Task ToggleSpindleAsync() => await Machine.SetSpindleAsync(!Machine.SpindleOn);
    [RelayCommand] private void ZeroX() => Machine.ZeroAxis(Axis.X);
    [RelayCommand] private void ZeroY() => Machine.ZeroAxis(Axis.Y);
    [RelayCommand] private void ZeroZ() => Machine.ZeroAxis(Axis.Z);
    [RelayCommand] private void ZeroAll() => Machine.ZeroAll();
    [RelayCommand] private void EStop() => Machine.EmergencyStop();
    [RelayCommand] private void ClearWarning() => LastWarning = "";

    // ---- ir a posición ----

    [ObservableProperty] private string targetX = "";
    [ObservableProperty] private string targetY = "";
    [ObservableProperty] private string targetZ = "";
    /// <summary>false = posición absoluta de trabajo; true = mover esa distancia desde donde está.</summary>
    [ObservableProperty] private bool moveRelative;

    [RelayCommand] private Task GoToX() => GoToAsync(TargetX, null, null);
    [RelayCommand] private Task GoToY() => GoToAsync(null, TargetY, null);
    [RelayCommand] private Task GoToZ() => GoToAsync(null, null, TargetZ);
    [RelayCommand] private Task GoToXyz() => GoToAsync(TargetX, TargetY, TargetZ);

    private async Task GoToAsync(string? x, string? y, string? z)
    {
        if (!TryParseMm(x, "X", out var vx) || !TryParseMm(y, "Y", out var vy) || !TryParseMm(z, "Z", out var vz))
            return;
        if (vx == null && vy == null && vz == null)
        {
            LastWarning = Ui.Text("Escribe un valor en mm para X, Y o Z.", "Enter a value in mm for X, Y or Z.");
            return;
        }
        await Machine.MoveToAsync(vx, vy, vz, MoveRelative);
    }

    /// <summary>Acepta punto o coma decimal; vacío = no mover ese eje.</summary>
    private bool TryParseMm(string? text, string axis, out double? value)
    {
        value = null;
        if (string.IsNullOrWhiteSpace(text)) return true;
        var t = text.Trim().Replace(',', '.');
        if (double.TryParse(t, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var v) && double.IsFinite(v))
        {
            value = v;
            return true;
        }
        LastWarning = (Ui.English ? $"Invalid {axis} value: \"{text}\"." : $"Valor de {axis} no válido: \"{text}\".");
        return false;
    }

    // ---- jog desde la vista (presionar/soltar) ----

    public void JogPress(Axis axis, int dir)
    {
        if (JogStepMm is double mm)
            _ = Machine.JogStepAsync(axis, dir, mm);
        else
            Machine.StartJog(axis, dir);
    }

    public void JogRelease(Axis axis)
    {
        if (JogStepMm == null)
            Machine.StopJog(axis);
    }

    public void Shutdown()
    {
        _uiTimer.Stop();
        Machine.Dispose();
    }
}
