using System.Collections.ObjectModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Jobs;

namespace Tostatronic.Cnc.App;

/// <summary>Lógica de la ventana "PCB desde Gerber": cargar placa, validar, generar trayectorias,
/// guardar los .nc, mandarlos a la máquina y pasar el aislamiento al repaso de pistas.</summary>
public partial class CamViewModel : ObservableObject, IDisposable
{
    private readonly MainViewModel _main;
    private BoardModel? _board;
    private string? _sourcePath;
    private KiCadExport? _kiCadImport;
    private string? _kiCadCli;
    private CancellationTokenSource? _importCancellation;
    private bool _disposed;

    [ObservableProperty] private bool isImporting;

    public CamViewModel(MainViewModel main)
    {
        _main = main;
        Presets = new ObservableCollection<CamPreset>(CamPresetStore.Load());
        selectedPreset = Presets[0];
        travelXMm = main.Machine.Settings.TravelXMm;
        travelYMm = main.Machine.Settings.TravelYMm;
    }

    public ObservableCollection<CamPreset> Presets { get; }
    [ObservableProperty] private CamPreset? selectedPreset;
    [ObservableProperty] private string boardInfo = Ui.Text("Abre una placa KiCad (.kicad_pcb), un ZIP de fabricación o una carpeta Gerber.", "Open a KiCad PCB (.kicad_pcb), manufacturing ZIP, or Gerber folder.");
    [ObservableProperty] private string resultInfo = "";
    [ObservableProperty] private string warningsText = "";
    [ObservableProperty] private string infoText = "";
    public string[] FaceChoices { get; } = { Ui.Text("Inferior (espejo, cobre arriba)", "Bottom (mirrored, copper up)"), Ui.Text("Superior (sin espejo)", "Top (not mirrored)") };
    [ObservableProperty] private int faceIndex; // 0 = inferior (espejo), 1 = superior
    public string[] OrientationChoices { get; } = { Ui.Text("Automática (gira 90° solo si no cabe)", "Automatic (rotate 90° only if needed)"), Ui.Text("Sin girar", "No rotation"), Ui.Text("Girada 90°", "Rotated 90°") };
    [ObservableProperty] private int orientationIndex; // 0 = automática, 1 = sin girar, 2 = girada 90°
    [ObservableProperty] private double outlineMarginMm = 2.0;
    [ObservableProperty] private bool dropStrayCopper = true;
    [ObservableProperty] private double travelXMm;
    [ObservableProperty] private double travelYMm;
    [ObservableProperty] private string outputFolder = "";
    [ObservableProperty] private string? selectedFile;
    [ObservableProperty] private bool hasBoard;
    [ObservableProperty] private bool hasResult;

    public ObservableCollection<string> GeneratedFiles { get; } = new();

    public CamResult? Result { get; private set; }
    public event Action? ResultChanged;

    /// <summary>Pide abrir el repaso de pistas con el aislamiento generado (contenido, nombre, ruta ya guardada si la hay).</summary>
    public event Action<string, string, string?>? RepasoRequested;

    /// <summary>Pide abrir el asistente de dos caras (placa, preset, opciones, carpeta de salida).</summary>
    public event Action<BoardModel, CamPreset, CamOptions, string>? TwoSidedRequested;

    [RelayCommand]
    private async Task OpenKiCadAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = Ui.Text("Abrir placa KiCad", "Open KiCad PCB"),
            Filter = "KiCad PCB (*.kicad_pcb)|*.kicad_pcb",
        };
        if (dlg.ShowDialog() != true) return;
        _kiCadCli = _kiCadCli != null && File.Exists(_kiCadCli) ? _kiCadCli : KiCadExport.FindCli();
        if (_kiCadCli == null)
        {
            var cli = new OpenFileDialog
            {
                Title = Ui.Text("Selecciona kicad-cli.exe (instala KiCad 8 o posterior)", "Select kicad-cli.exe (install KiCad 8 or later)"),
                Filter = "KiCad CLI (kicad-cli.exe)|kicad-cli.exe",
                FileName = "kicad-cli.exe",
            };
            if (cli.ShowDialog() != true) return;
            _kiCadCli = cli.FileName;
        }

        ClearSource();
        IsImporting = true;
        BoardInfo = Ui.Text("Exportando la placa con KiCad…", "Exporting the PCB with KiCad…");
        using var cancellation = new CancellationTokenSource();
        _importCancellation = cancellation;
        try
        {
            var session = await KiCadExport.ExportAsync(_kiCadCli, dlg.FileName, cancellation.Token);
            if (_disposed) { session.Dispose(); return; }
            _kiCadImport = session;
            _sourcePath = session.Folder;
            LoadBoard(Path.GetDirectoryName(dlg.FileName));
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ClearSource();
                BoardInfo = Ui.Text("No se pudo importar KiCad: ", "KiCad import failed: ") + ex.Message;
            }
        }
        finally
        {
            _importCancellation = null;
            if (!_disposed) IsImporting = false;
        }
    }

    private void ClearSource()
    {
        _kiCadImport?.Dispose();
        _kiCadImport = null;
        _sourcePath = null;
        _board = null;
        Result = null;
        HasBoard = HasResult = false;
        GeneratedFiles.Clear();
        SelectedFile = null;
        ResultInfo = InfoText = WarningsText = "";
        ResultChanged?.Invoke();
    }

    public void Dispose()
    {
        _disposed = true;
        _importCancellation?.Cancel();
        _kiCadImport?.Dispose();
    }

    [RelayCommand]
    private void OpenZip()
    {
        var dlg = new OpenFileDialog
        {
            Title = Ui.Text("Abrir Gerber (ZIP de fabricación)", "Open Gerber (manufacturing ZIP)"),
            Filter = Ui.Text("ZIP de fabricación (*.zip)|*.zip|Todos (*.*)|*.*", "Manufacturing ZIP (*.zip)|*.zip|All files (*.*)|*.*"),
        };
        if (dlg.ShowDialog() != true) return;
        ClearSource();
        _sourcePath = dlg.FileName;
        LoadBoard(Path.GetDirectoryName(dlg.FileName)!);
    }

    /// <summary>Abre un ZIP de fabricación o una carpeta sin pasar por el diálogo (argumento --gerber).</summary>
    public void OpenPath(string path)
    {
        ClearSource();
        _sourcePath = path;
        LoadBoard(Directory.Exists(path) ? path : Path.GetDirectoryName(path));
    }

    [RelayCommand]
    private void OpenFolder()
    {
        var dlg = new OpenFolderDialog { Title = Ui.Text("Carpeta con los Gerber y los barrenos", "Folder containing Gerber and drill files") };
        if (dlg.ShowDialog() != true) return;
        ClearSource();
        _sourcePath = dlg.FolderName;
        LoadBoard(dlg.FolderName);
    }

    private BoardLoadOptions LoadOptions => new()
    {
        DropStrayCopper = DropStrayCopper,
        OutlineMarginMm = OutlineMarginMm,
    };

    private void LoadBoard(string? folder)
    {
        if (_sourcePath == null) return;
        try
        {
            _board = _kiCadImport != null ? _kiCadImport.LoadBoard(LoadOptions) : BoardLoader.LoadPath(_sourcePath, LoadOptions);
            if (folder != null) OutputFolder = folder;
            HasBoard = true;
            // la cara que trae pistas; si la elegida no tiene cobre, la otra
            int preferred = _board.PreferredFace == BoardFace.Bottom ? 0 : 1;
            if (FaceIndex != preferred)
                FaceIndex = preferred; // dispara Generate()
            else
                Generate();
            BoardInfo = $"{_board.Name} · {_board.Source} · {_board.WidthMm:F1} × {_board.HeightMm:F1} mm" +
                        (_board.OutlineSynthetic ? Ui.Text(" (cobre + margen)", " (copper + margin)") : "") +
                        (Ui.English ? $" · {_board.Drills.Count} holes · " : $" · {_board.Drills.Count} barrenos · ") +
                        (_board.IsSingleLayer ? Ui.Text("UNA capa", "ONE layer") : Ui.Text("DOS capas", "TWO layers")) + Ui.Text(" · pistas en: ", " · traces on: ") +
                        (Ui.English ? $"{(_board.BottomHasTraces ? "bottom " : "")}{(_board.TopHasTraces ? "top" : "")}" : $"{(_board.BottomHasTraces ? "inferior " : "")}{(_board.TopHasTraces ? "superior" : "")}").Trim();
        }
        catch (Exception ex)
        {
            _board = null;
            HasBoard = false;
            HasResult = false;
            Result = null;
            GeneratedFiles.Clear();
            SelectedFile = null;
            ResultInfo = "";
            BoardInfo = Ui.Text("No se pudo cargar: ", "Could not load: ") + ex.Message;
            InfoText = "";
            WarningsText = "";
            ResultChanged?.Invoke();
        }
    }

    private BoardFace Face => FaceIndex == 0 ? BoardFace.Bottom : BoardFace.Top;

    partial void OnFaceIndexChanged(int value) => Generate();
    partial void OnOrientationIndexChanged(int value) => Generate();
    partial void OnOutlineMarginMmChanged(double value) => LoadBoard(null);
    partial void OnDropStrayCopperChanged(bool value) => LoadBoard(null);

    partial void OnTravelXMmChanged(double value) { SaveTravel(); Generate(); }
    partial void OnTravelYMmChanged(double value) { SaveTravel(); Generate(); }

    private void SaveTravel()
    {
        var s = _main.Machine.Settings;
        if (TravelXMm <= 0 || TravelYMm <= 0) return;
        if (Math.Abs(s.TravelXMm - TravelXMm) < 1e-9 && Math.Abs(s.TravelYMm - TravelYMm) < 1e-9) return;
        s.TravelXMm = TravelXMm;
        s.TravelYMm = TravelYMm;
        try { s.Save(); } catch (Exception) { /* sin permisos: se queda en memoria */ }
    }

    [RelayCommand]
    private void Generate()
    {
        if (_board == null || SelectedPreset == null) return;
        try
        {
            Result = CamGenerator.Generate(_board, Face, SelectedPreset, CurrentOptions);
            int rings = Result.Isolation.Count;
            double minutes = Result.IsolationLengthMm / Math.Max(1, SelectedPreset.FeedMmMin);
            ResultInfo = (Ui.English ? $"{Result.WidthMm:F1} × {Result.HeightMm:F1} mm on the CNC{(Result.Rotated ? " (rotated 90°)" : "")} · " : $"{Result.WidthMm:F1} × {Result.HeightMm:F1} mm sobre la CNC{(Result.Rotated ? " (girada 90°)" : "")} · ") +
                         (Ui.English ? $"{rings} isolation loops, {Result.IsolationLengthMm / 1000:F2} m (~{minutes:F0} min) · " : $"{rings} anillos de aislamiento, {Result.IsolationLengthMm / 1000:F2} m (~{minutes:F0} min) · ") +
                         (Ui.English ? $"{Result.DrillCount} holes with {Result.DrillGroups.Count} drill bit(s) · " : $"{Result.DrillCount} barrenos en {Result.DrillGroups.Count} broca(s) · ") +
                         (Ui.English ? $"outline {(Result.Contour.Count > 0 ? $"{Result.ContourDepths.Count} passes" : "—")} · {Result.Files.Count} files" : $"contorno {(Result.Contour.Count > 0 ? $"{Result.ContourDepths.Count} pasadas" : "—")} · {Result.Files.Count} archivos");
            WarningsText = string.Join("\n", Result.Warnings.Select(w => "⚠ " + w));
            InfoText = string.Join("\n", Result.Info.Select(i => "• " + i));
            HasResult = true;
        }
        catch (Exception ex)
        {
            Result = null;
            ResultInfo = "";
            InfoText = "";
            WarningsText = "⚠ " + ex.Message;
            HasResult = false;
        }
        GeneratedFiles.Clear();
        SelectedFile = null;
        ResultChanged?.Invoke();
    }

    [RelayCommand]
    private void SaveFiles()
    {
        if (Result == null) return;
        if (string.IsNullOrWhiteSpace(OutputFolder) || !Directory.Exists(OutputFolder))
        {
            WarningsText = Ui.Text("⚠ Elige una carpeta de salida válida.", "⚠ Choose a valid output folder.");
            return;
        }
        GeneratedFiles.Clear();
        foreach (var (name, content) in Result.Files)
        {
            string path = Path.Combine(OutputFolder, name);
            File.WriteAllText(path, content);
            GeneratedFiles.Add(path);
        }
        // reporte de validación junto a los .nc
        string report = Path.Combine(OutputFolder, CamReport.FileNameFor(Result));
        File.WriteAllText(report, BuildReport());
        SelectedFile = GeneratedFiles.FirstOrDefault();
        ResultInfo = (Ui.English ? $"{GeneratedFiles.Count} files saved to {OutputFolder} (plus {Path.GetFileName(report)})" : $"{GeneratedFiles.Count} archivos guardados en {OutputFolder} (más {Path.GetFileName(report)})");
    }

    /// <summary>Texto del reporte de validación: lo mismo que se ve en pantalla, para dejarlo junto a los .nc.</summary>
    public string BuildReport() =>
        Result == null || SelectedPreset == null ? "" : CamReport.Build(Result, SelectedPreset, CurrentOptions, _kiCadImport?.BoardPath ?? _sourcePath);

    private CamOptions CurrentOptions => new()
    {
        Rotation = OrientationIndex switch { 1 => RotationMode.None, 2 => RotationMode.Rotate90, _ => RotationMode.Auto },
        TravelXMm = TravelXMm > 0 ? TravelXMm : 100,
        TravelYMm = TravelYMm > 0 ? TravelYMm : 140,
    };

    [RelayCommand]
    private void PickOutputFolder()
    {
        var dlg = new OpenFolderDialog { Title = Ui.Text("Carpeta de salida para los .nc", "Output folder for .nc files") };
        if (dlg.ShowDialog() == true)
            OutputFolder = dlg.FolderName;
    }

    [RelayCommand]
    private void LoadIntoMachine()
    {
        if (SelectedFile != null)
            _main.LoadProgramFromPath(SelectedFile);
    }

    [RelayCommand]
    private void OpenRepaso()
    {
        if (Result == null) return;
        var (name, content) = Result.Files[0]; // el aislamiento siempre va primero
        string? saved = GeneratedFiles.FirstOrDefault(f => Path.GetFileName(f) == name);
        RepasoRequested?.Invoke(content, name, saved ?? (Directory.Exists(OutputFolder) ? Path.Combine(OutputFolder, name) : null));
    }

    [RelayCommand]
    private void OpenTwoSided()
    {
        if (_board == null || SelectedPreset == null) return;
        if (!_board.HasFace(BoardFace.Bottom) || !_board.HasFace(BoardFace.Top))
        {
            WarningsText = Ui.Text("⚠ Esta placa solo trae cobre en una cara: para el asistente de dos caras hacen falta las capas ", "⚠ This board has copper on only one side: the double-sided wizard requires both ") +
                           Ui.Text("de cobre superior e inferior en el ZIP.", "top and bottom copper layers in the source.");
            return;
        }
        // copia del preset: lo que se edite después en esta ventana no cambia un trabajo de dos caras ya empezado
        TwoSidedRequested?.Invoke(_board, SelectedPreset.Clone(), CurrentOptions, OutputFolder);
    }

    [RelayCommand]
    private void SavePresets()
    {
        CamPresetStore.Save(Presets.ToList());
        ResultInfo = Ui.Text("Presets guardados.", "Presets saved.");
    }
}
