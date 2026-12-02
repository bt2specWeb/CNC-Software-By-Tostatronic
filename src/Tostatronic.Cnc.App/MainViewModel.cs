using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Machine;
using Tostatronic.Cnc.Core.Motion;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.App;

public partial class MainViewModel : ObservableObject
{
    public MachineController Machine { get; } = new();

    private readonly Dispatcher _dispatcher = Application.Current.Dispatcher;
    private readonly DispatcherTimer _uiTimer;

    public ObservableCollection<string> Ports { get; } = new();
    public ObservableCollection<string> ConsoleLines { get; } = new();

    [ObservableProperty] private string? selectedPort;
    [ObservableProperty] private bool simulationMode;
    [ObservableProperty] private bool isConnected;
    [ObservableProperty] private string statusText = "sin conexión";
    [ObservableProperty] private string connectText = "Conectar";
    [ObservableProperty] private string xText = "+0.000";
    [ObservableProperty] private string yText = "+0.000";
    [ObservableProperty] private string zText = "+0.000";
    [ObservableProperty] private bool spindleOn;
    [ObservableProperty] private double speedPercent = 100;
    [ObservableProperty] private string speedText = "100 %";
    [ObservableProperty] private string fileName = "(sin archivo)";
    [ObservableProperty] private string fileInfo = "";
    [ObservableProperty] private double progress;
    [ObservableProperty] private string progressText = "";
    [ObservableProperty] private string currentLineText = "";
    [ObservableProperty] private string elapsedText = "00:00:00";
    [ObservableProperty] private bool detailedLog;
    [ObservableProperty] private string lastWarning = "";
    [ObservableProperty] private bool probeLatch;
    [ObservableProperty] private string levelingText = "sin calibrar";
    [ObservableProperty] private bool applyLeveling;
    [ObservableProperty] private bool isCalibrating;
    [ObservableProperty] private string autoLevelText = "📐 CALIBRAR ALTURA";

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
        // sin pasar por el setter: no hay que volver a guardar el ajuste que se acaba de leer
        autoLevelRasterMm = Machine.Settings.AutoLevelRasterMm;
        if (!RasterOptions.Contains(autoLevelRasterMm))
        {
            int at = 0;
            while (at < RasterOptions.Count && RasterOptions[at] < autoLevelRasterMm) at++;
            RasterOptions.Insert(at, autoLevelRasterMm);
        }

        Machine.Changed += () => _dispatcher.BeginInvoke(RefreshFromMachine);
        Machine.Log += msg => AddConsole(msg);
        Machine.Warning += msg =>
        {
            AddConsole("⚠ " + msg);
            _dispatcher.BeginInvoke(() => LastWarning = msg);
        };
        Machine.RawTraffic += (data, outgoing) =>
        {
            if (DetailedLog)
                AddConsole((outgoing ? "TX " : "RX ") + BitConverter.ToString(data));
        };
        Machine.LevelingProgress += (done, total, mm) => _dispatcher.BeginInvoke(() =>
            LevelingText = $"sondeo {done}/{total} · {mm:+0.000;-0.000} mm");

        _uiTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _uiTimer.Tick += (_, _) => RefreshJobInfo();
        _uiTimer.Start();

        RefreshPorts();
        SimulationMode = Ports.Count == 0;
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
        catch (Exception ex) { AddConsole("⚠ No se pudo guardar el ajuste: " + ex.Message); }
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
            if (n == 0) { ProbeEstimateText = "sin cortes que sondear"; return; }
            // 1.15–1.55 s por punto, medido con el software de Wegstr (2026-10-21)
            int lo = Math.Max(1, (int)Math.Round(n * 1.15 / 60));
            int hi = Math.Max(lo, (int)Math.Ceiling(n * 1.55 / 60));
            ProbeEstimateText = lo == hi ? $"{n} puntos · ≈ {lo} min" : $"{n} puntos · ≈ {lo}–{hi} min";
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
        ConnectText = IsConnected ? "Desconectar" : "Conectar";
        StatusText = Machine.Status.Texto() + (Machine.SimulationMode && IsConnected ? "  ·  SIMULACIÓN" : "");
        XText = Machine.Xmm.ToString("+0.000;-0.000");
        YText = Machine.Ymm.ToString("+0.000;-0.000");
        ZText = Machine.Zmm.ToString("+0.000;-0.000");
        SpindleOn = Machine.SpindleOn;
        ProbeLatch = Machine.ProbeLatch;
        IsCalibrating = Machine.Status == MachineStatus.Calibrando;
        // la calibración en curso o pausada ya tiene su rejilla: no se cambia a medias
        CanChangeRaster = !IsCalibrating && !Machine.HasPausedCalibration;
        AutoLevelText = Machine.HasPausedCalibration ? "📐 CONTINUAR CALIBRACIÓN" : "📐 CALIBRAR ALTURA";
        ApplyLeveling = Machine.ApplyLeveling;
        if (!IsCalibrating)
            LevelingText = Machine.Leveling is { HasOffsets: true } lv
                ? $"{lv.OffsetCount} puntos · {lv.MinOffsetMm:+0.000;-0.000} … {lv.MaxOffsetMm:+0.000;-0.000} mm"
                : "sin calibrar";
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
            ? $"Línea {job.CurrentSourceLine}: {job.CurrentLineText}"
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
            AddConsole("Modo simulación activo: no hace falta buscar, solo Conectar.");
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
            Title = "Cargar G-code",
            Filter = "G-code (*.nc;*.gcode;*.ngc;*.tap;*.txt)|*.nc;*.gcode;*.ngc;*.tap;*.txt|Todos (*.*)|*.*",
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
            FileInfo = $"{p.RawLines.Count} líneas · X {p.MinX:F1}…{p.MaxX:F1} · Y {p.MinY:F1}…{p.MaxY:F1} · Z mín {p.MinZ:F2} mm";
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
            LastWarning = "Escribe un valor en mm para X, Y o Z.";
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
        LastWarning = $"Valor de {axis} no válido: \"{text}\".";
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
