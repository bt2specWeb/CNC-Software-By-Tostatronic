using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Gerber;
using Tostatronic.Cnc.Cam.Jobs;
using Tostatronic.Cnc.Core.Machine;
using Tostatronic.Cnc.Core.TwoSided;

namespace Tostatronic.Cnc.App;

/// <summary>Un paso del asistente en la lista de la izquierda.</summary>
public partial class DosCarasStep : ObservableObject
{
    public required string Title { get; init; }
    [ObservableProperty] private bool isCurrent;
    [ObservableProperty] private bool isDone;
}

/// <summary>Un archivo .nc del paso: se muestra el nombre y se carga por su ruta.</summary>
public sealed record DosCarasFile(string Name, string Path)
{
    public override string ToString() => Name;
}

/// <summary>Un renglón de la tabla de barrenos de calibración.</summary>
public partial class DosCarasPoint : ObservableObject
{
    public required int Index { get; init; }
    public required int Number { get; init; }
    public string Name => (Ui.English ? $"Hole {Number}" : $"Barreno {Number}");
    public override string ToString() => Name; // lo que leen los lectores de pantalla en la tabla
    [ObservableProperty] private string expectedText = "";
    [ObservableProperty] private string measuredText = Ui.Text("sin capturar", "not captured");
    [ObservableProperty] private string errorText = "";
    [ObservableProperty] private bool isBad;
    [ObservableProperty] private bool isCaptured;
}

/// <summary>
/// Asistente de PCB de dos caras: elegir los barrenos de calibración, fresar y barrenar la
/// cara 1, voltear, capturar los barrenos con la máquina (prediciendo el siguiente con lo ya
/// capturado) y generar la cara 2 corregida. Cada paso trae sus instrucciones en pantalla. La
/// sesión se guarda junto a los .nc para poder retomarla.
/// </summary>
public partial class DosCarasViewModel : ObservableObject
{
    /// <summary>Lo que se sube Z antes de ir de un barreno al siguiente (mm).</summary>
    private const double LiftMm = 3.0;

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public MainViewModel Main { get; }
    private readonly BoardModel _board;
    private readonly CamOptions _options;
    public CamPreset Preset { get; }

    private List<DrillHole> _chosen = new();
    private List<CalibrationHole> _holes = new();
    private TwoSidedCalibration? _cal;
    private double? _liftZ;
    private bool _restoring;

    public CamResult? First { get; private set; }
    public CamResult? Second { get; private set; }

    /// <summary>La cara que se dibuja en este paso.</summary>
    public CamResult? Shown => Step <= 2 ? First : Second;

    /// <summary>Hay que redibujar; true = además reajustar el zoom.</summary>
    public event Action<bool>? SceneChanged;
    public event Action? CloseRequested;

    public ObservableCollection<DosCarasStep> Steps { get; } = new()
    {
        new DosCarasStep { Title = Ui.Text("1. Colocar los barrenos de calibración", "1. Place the registration holes") },
        new DosCarasStep { Title = Ui.Text("2. Fresar y barrenar la cara 1", "2. Mill and drill side 1") },
        new DosCarasStep { Title = Ui.Text("3. Voltear la placa", "3. Flip the board") },
        new DosCarasStep { Title = Ui.Text("4. Calibrar: capturar los barrenos", "4. Calibrate: capture the registration holes") },
        new DosCarasStep { Title = Ui.Text("5. Fresar la cara 2 y cortar", "5. Mill side 2 and cut out the board") },
    };

    public ObservableCollection<DosCarasFile> StepFiles { get; } = new();
    public ObservableCollection<DosCarasPoint> Points { get; } = new();

    [ObservableProperty] private int step = 1;
    public string[] FirstFaceChoices { get; } = { Ui.Text("Inferior (recomendado)", "Bottom (recommended)"), Ui.Text("Superior", "Top") };
    [ObservableProperty] private int firstFaceIndex; // 0 = primero la inferior, 1 = primero la superior
    [ObservableProperty] private double calDiameterMm = TwoSidedJob.DefaultDiameterMm;
    [ObservableProperty] private string outputFolder = "";
    [ObservableProperty] private string stepTitle = "";
    [ObservableProperty] private string instructions = "";
    [ObservableProperty] private string previewTitle = "";
    [ObservableProperty] private string warningsText = "";
    [ObservableProperty] private string noticeText = "";
    [ObservableProperty] private string fitText = "";
    [ObservableProperty] private string goText = Ui.Text("Ir al barreno", "Go to hole");
    [ObservableProperty] private string captureText = Ui.Text("Capturar", "Capture");
    [ObservableProperty] private string nextText = Ui.Text("Siguiente ▶", "Next ▶");
    [ObservableProperty] private bool errorOverTolerance;
    [ObservableProperty] private bool acceptError;
    [ObservableProperty] private bool showSetup;
    [ObservableProperty] private bool showFiles;
    [ObservableProperty] private bool showCalibration;
    [ObservableProperty] private bool canGoBack;
    [ObservableProperty] private DosCarasFile? selectedFile;
    [ObservableProperty] private DosCarasPoint? selectedPoint;

    public DosCarasViewModel(MainViewModel main, BoardModel board, CamPreset preset, CamOptions options, string outputFolder)
    {
        Main = main;
        _board = board;
        Preset = preset;
        _options = options;
        this.outputFolder = outputFolder;
        firstFaceIndex = 0;

        if (!TryRestoreSession())
        {
            _chosen = TwoSidedJob.PlaceHoles(_board, CalDiameterMm);
            Regenerate(resetCalibration: true);
        }
        ApplyStep(refit: true);
    }

    private BoardFace FirstFace => FirstFaceIndex == 0 ? BoardFace.Bottom : BoardFace.Top;
    private static string FaceName(BoardFace f) => f == BoardFace.Bottom ? Ui.Text("inferior", "bottom") : Ui.Text("superior", "top");
    private string FirstName => FaceName(FirstFace);
    private string SecondName => FaceName(TwoSidedJob.Other(FirstFace));

    // ---- generación ----

    /// <summary>Vuelve a generar las dos caras con los barrenos elegidos y la corrección vigente.</summary>
    private void Regenerate(bool resetCalibration)
    {
        try
        {
            _holes = TwoSidedJob.Number(_board, FirstFace, _options, _chosen);
            if (resetCalibration)
            {
                _cal = _holes.Count >= 2 ? new TwoSidedCalibration(TwoSidedJob.CaptureOrder(_holes)) : null;
                _liftZ = null;
                RebuildPoints();
            }
            First = TwoSidedJob.GenerateFirst(_board, FirstFace, Preset, _options, _holes);
            Second = TwoSidedJob.GenerateSecond(_board, FirstFace, Preset, _options, _holes,
                                                _cal is { IsUsable: true } ? _cal.Current : null);
            // el aviso de "placa de dos capas" sobra aquí: este asistente es justo para eso
            WarningsText = string.Join("\n", First.Warnings.Concat(Second.Warnings).Distinct()
                .Where(w => !w.StartsWith("Placa de DOS capas", StringComparison.Ordinal) &&
                            !w.StartsWith("TWO-layer board:", StringComparison.Ordinal)).Select(w => "⚠ " + w));
        }
        catch (Exception ex)
        {
            First = Second = null;
            WarningsText = "⚠ " + ex.Message;
        }
    }

    private void RebuildPoints()
    {
        Points.Clear();
        if (_cal == null) return;
        for (int i = 0; i < _cal.Points.Count; i++)
            Points.Add(new DosCarasPoint { Index = i, Number = _cal.Points[i].Number });
        RefreshPoints();
        SelectedPoint = Points.FirstOrDefault();
    }

    private static string Xy(double x, double y) => $"X {x.ToString("0.00", Inv)}  Y {y.ToString("0.00", Inv)}";

    /// <summary>Actualiza la tabla, el resumen del ajuste y los textos de los botones.</summary>
    private void RefreshPoints()
    {
        if (_cal == null) { FitText = ""; ErrorOverTolerance = false; return; }
        foreach (var row in Points)
        {
            var p = _cal.Points[row.Index];
            var (ex, ey) = _cal.Predict(row.Index);
            row.ExpectedText = Ui.Text("esperado ", "expected ") + Xy(ex, ey);
            row.IsCaptured = p.IsCaptured;
            row.MeasuredText = p.IsCaptured ? Ui.Text("medido ", "measured ") + Xy(p.MeasuredX, p.MeasuredY) : Ui.Text("sin capturar", "not captured");
            double? err = _cal.ErrorMm(row.Index);
            row.ErrorText = err is double e ? $"error {e.ToString("0.00", Inv)} mm" : "";
            row.IsBad = err is double e2 && e2 > TwoSidedCalibration.ToleranceMm + 1e-9;
        }

        if (!_cal.IsUsable)
        {
            FitText = _cal.CapturedCount == 0
                ? Ui.Text("Aún no hay barrenos capturados.", "No registration holes have been captured yet.")
                : Ui.Text("Con un barreno solo se conoce el desplazamiento; falta al menos otro para medir el giro.", "One hole determines only the translation; at least one more is needed to measure rotation.");
            ErrorOverTolerance = false;
        }
        else
        {
            var t = _cal.Current;
            // cuánto se movió el centro del grupo de barrenos
            double cx = _cal.Points.Average(p => p.NominalX), cy = _cal.Points.Average(p => p.NominalY);
            var (mx, my) = t.Apply(cx, cy);
            var lines = new List<string>
            {
                (Ui.English ? $"Rotation {t.AngleDeg.ToString("+0.000;-0.000", Inv)}°  ·  offset X {(mx - cx).ToString("+0.00;-0.00", Inv)}  Y {(my - cy).ToString("+0.00;-0.00", Inv)} mm" : $"Giro {t.AngleDeg.ToString("+0.000;-0.000", Inv)}°  ·  desplazamiento X {(mx - cx).ToString("+0.00;-0.00", Inv)}  Y {(my - cy).ToString("+0.00;-0.00", Inv)} mm"),
                (Ui.English ? $"Maximum error {_cal.MaxErrorMm.ToString("0.00", Inv)} mm (limit {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)})" : $"Error máximo {_cal.MaxErrorMm.ToString("0.00", Inv)} mm (límite {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)})") +
                (_cal.WithinTolerance ? "  ✔" : Ui.Text("  ✖ vuelve a capturar el barreno con más error", "  ✖ recapture the hole with the largest error")),
            };
            foreach (var d in _cal.Distances())
                lines.Add((Ui.English ? $"Distance {d.A}–{d.B}: measured {d.MeasuredMm.ToString("0.00", Inv)} · design {d.DesignMm.ToString("0.00", Inv)} " : $"Distancia {d.A}–{d.B}: medida {d.MeasuredMm.ToString("0.00", Inv)} · diseño {d.DesignMm.ToString("0.00", Inv)} ") +
                          $"({(d.MeasuredMm - d.DesignMm).ToString("+0.00;-0.00", Inv)})");
            FitText = string.Join("\n", lines);
            ErrorOverTolerance = !_cal.WithinTolerance;
        }
        if (!ErrorOverTolerance) AcceptError = false;
        UpdateButtonTexts();
    }

    private void UpdateButtonTexts()
    {
        if (SelectedPoint is { } row)
        {
            GoText = (Ui.English ? $"➜ Go to hole {row.Number}" : $"➜ Ir al barreno {row.Number}");
            CaptureText = row.IsCaptured ? (Ui.English ? $"Recapture hole {row.Number}" : $"Volver a capturar el {row.Number}") : (Ui.English ? $"Capture hole {row.Number}" : $"Capturar barreno {row.Number}");
        }
        else
        {
            GoText = Ui.Text("➜ Ir al barreno", "➜ Go to hole");
            CaptureText = Ui.Text("Capturar", "Capture");
        }
    }

    partial void OnSelectedPointChanged(DosCarasPoint? value)
    {
        UpdateButtonTexts();
        SceneChanged?.Invoke(false);
    }

    /// <summary>Marcas de los barrenos de calibración para el dibujo del paso actual.</summary>
    public IReadOnlyList<CalMarker> Markers
    {
        get
        {
            var list = new List<CalMarker>();
            if (Shown is not { } r) return list;
            foreach (var (number, at) in r.CalibrationHoles)
            {
                var state = CalMarkerState.Pending;
                if (Step >= 4)
                {
                    var row = Points.FirstOrDefault(p => p.Number == number);
                    if (row != null)
                        state = Step == 4 && ReferenceEquals(row, SelectedPoint) ? CalMarkerState.Current
                            : row.IsBad ? CalMarkerState.Bad
                            : row.IsCaptured ? CalMarkerState.Done
                            : CalMarkerState.Pending;
                }
                list.Add(new CalMarker(number, new Point(at.x, at.y), state));
            }
            return list;
        }
    }

    // ---- paso 1: barrenos y cara inicial ----

    partial void OnFirstFaceIndexChanged(int value)
    {
        if (_restoring) return;
        // los barrenos siguen en el mismo lugar del diseño; cambia su numeración
        Regenerate(resetCalibration: true);
        ApplyStep(refit: true);
    }

    /// <summary>Clic en el dibujo (paso 1), en mm de trabajo de la cara 1: sobre un barreno de calibración lo
    /// quita; en cualquier otro punto pone uno nuevo ahí (redondeado a 0.1 mm).</summary>
    public void ClickAt(double workX, double workY)
    {
        if (Step != 1 || First == null) return;
        var d = CamGenerator.WorkToDesign(_board, FirstFace, _options, workX, workY);
        int near = _chosen.FindIndex(h => double.Hypot(h.X - d.x, h.Y - d.y) <= Math.Max(1.5, h.Diameter));
        if (near >= 0)
        {
            _chosen.RemoveAt(near);
            NoticeText = "";
        }
        else if (_chosen.Count >= TwoSidedJob.MaxHoles)
        {
            NoticeText = (Ui.English ? $"There are already {TwoSidedJob.MaxHoles} registration holes: remove one (click it) before adding another." : $"Ya hay {TwoSidedJob.MaxHoles} barrenos de calibración: quita uno (clic sobre él) antes de poner otro.");
            return;
        }
        else
        {
            _chosen.Add(new DrillHole(Math.Round(d.x, 1), Math.Round(d.y, 1), CalDiameterMm));
            NoticeText = "";
        }
        Regenerate(resetCalibration: true);
        ApplyStep(refit: false);
    }

    partial void OnCalDiameterMmChanged(double value)
    {
        if (_restoring) return;
        if (value is < 0.3 or > 6.0 || double.IsNaN(value))
        {
            CalDiameterMm = TwoSidedJob.DefaultDiameterMm; // vuelve a entrar aquí con el valor bueno
            return;
        }
        // mismos lugares, otra broca
        _chosen = _chosen.Select(h => new DrillHole(h.X, h.Y, value)).ToList();
        Regenerate(resetCalibration: true);
        ApplyStep(refit: false);
    }

    [RelayCommand]
    private void AutoPick()
    {
        _chosen = TwoSidedJob.PlaceHoles(_board, CalDiameterMm);
        NoticeText = _chosen.Count < TwoSidedJob.MaxHoles
            ? Ui.Text("No hubo lugar libre de cobre cerca de alguna esquina: pon los que falten con un clic sobre el dibujo.", "Some corners have no copper-free space: click the drawing to place any missing holes.")
            : "";
        Regenerate(resetCalibration: true);
        ApplyStep(refit: false);
    }

    [RelayCommand]
    private void PickOutputFolder()
    {
        var dlg = new OpenFolderDialog { Title = Ui.Text("Carpeta para los .nc de las dos caras", "Folder for the double-sided .nc files") };
        if (dlg.ShowDialog() == true)
            OutputFolder = dlg.FolderName;
    }

    // ---- navegación ----

    [RelayCommand]
    private void Next()
    {
        NoticeText = "";
        switch (Step)
        {
            case 1:
                if (First == null || Second == null)
                {
                    NoticeText = Ui.Text("No se pudieron generar las trayectorias; revisa los avisos.", "Could not generate the toolpaths; review the warnings.");
                    return;
                }
                if (_holes.Count < 2)
                {
                    NoticeText = Ui.Text("Pon al menos 2 barrenos de calibración (lo mejor son 4, cerca de las esquinas).", "Place at least 2 registration holes (ideally 4 near the corners).");
                    return;
                }
                if (!SaveFiles(First)) return;
                Step = 2;
                break;
            case 2:
            case 3:
                Step++;
                break;
            case 4:
                if (_cal is not { IsUsable: true })
                {
                    NoticeText = Ui.Text("Captura al menos 2 barrenos de calibración (lo mejor es capturarlos todos).", "Capture at least 2 registration holes (ideally capture all of them).");
                    return;
                }
                if (!_cal.WithinTolerance && !AcceptError)
                {
                    NoticeText = (Ui.English ? $"The error exceeds {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)} mm. Recapture the highlighted hole, " : $"El error pasa de {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)} mm. Vuelve a capturar el barreno marcado, ") +
                                 Ui.Text("o marca la casilla para continuar así.", "or check the box to continue anyway.");
                    return;
                }
                Regenerate(resetCalibration: false);
                if (Second == null || !SaveFiles(Second)) return;
                Step = 5;
                break;
            default:
                CloseRequested?.Invoke();
                return;
        }
    }

    [RelayCommand]
    private void Back()
    {
        if (Step <= 1) return;
        NoticeText = "";
        Step--;
    }

    /// <summary>Borra la sesión guardada y vuelve al paso 1.</summary>
    [RelayCommand]
    private void Restart()
    {
        try { if (File.Exists(SessionPath)) File.Delete(SessionPath); }
        catch (Exception) { /* si no se puede borrar, se sobrescribe después */ }
        _chosen = TwoSidedJob.PlaceHoles(_board, CalDiameterMm);
        Regenerate(resetCalibration: true);
        NoticeText = Ui.Text("Se empezó de nuevo desde el paso 1.", "Restarted from step 1.");
        if (Step == 1) ApplyStep(refit: true);
        else Step = 1;
    }

    partial void OnStepChanged(int value)
    {
        if (_restoring) return;
        ApplyStep(refit: true);
        SaveSession();
    }

    private List<string> PathsOf(CamResult? r) =>
        r == null ? new List<string>() : r.Files.Select(f => Path.Combine(OutputFolder, f.FileName)).ToList();

    private bool SaveFiles(CamResult r)
    {
        if (string.IsNullOrWhiteSpace(OutputFolder) || !Directory.Exists(OutputFolder))
        {
            NoticeText = Ui.Text("Elige una carpeta válida para guardar los archivos (paso 1).", "Choose a valid folder for saving the files (step 1).");
            return false;
        }
        try
        {
            foreach (var (name, content) in r.Files)
                File.WriteAllText(Path.Combine(OutputFolder, name), content);
            return true;
        }
        catch (Exception ex)
        {
            NoticeText = Ui.Text("No se pudieron guardar los archivos: ", "Could not save files: ") + ex.Message;
            return false;
        }
    }

    /// <summary>Pone los textos, los archivos y lo visible del paso actual.</summary>
    private void ApplyStep(bool refit)
    {
        for (int i = 0; i < Steps.Count; i++)
        {
            Steps[i].IsCurrent = i + 1 == Step;
            Steps[i].IsDone = i + 1 < Step;
        }
        ShowSetup = Step == 1;
        ShowFiles = Step is 2 or 5;
        ShowCalibration = Step == 4;
        CanGoBack = Step > 1;
        NextText = Step switch
        {
            1 => Ui.Text("Guardar cara 1 y seguir ▶", "Save side 1 and continue ▶"),
            2 => Ui.Text("Ya fresé y barrené la cara 1 ▶", "Side 1 milled and drilled ▶"),
            3 => Ui.Text("Ya volteé la placa ▶", "Board flipped ▶"),
            4 => Ui.Text("Generar la cara 2 ▶", "Generate side 2 ▶"),
            _ => Ui.Text("Terminar", "Finish"),
        };
        StepTitle = Steps[Step - 1].Title;

        StepFiles.Clear();
        foreach (var path in PathsOf(Step == 2 ? First : Step == 5 ? Second : null))
            StepFiles.Add(new DosCarasFile(Path.GetFileName(path), path));
        SelectedFile = StepFiles.FirstOrDefault();

        string first = FirstName, second = SecondName;
        PreviewTitle = Step <= 2
            ? (Ui.English ? $"SIDE 1 ({first.ToUpperInvariant()}) AS SEEN ON THE CNC · numbers indicate registration holes" : $"CARA 1 ({first.ToUpperInvariant()}) COMO SE VE SOBRE LA CNC · los números son los barrenos de calibración")
            : Step == 3
                ? (Ui.English ? $"SIDE 2 ({second.ToUpperInvariant()}) AS IT SHOULD LOOK AFTER FLIPPING" : $"CARA 2 ({second.ToUpperInvariant()}) COMO DEBE QUEDAR DESPUÉS DE VOLTEAR")
                : Step == 4
                    ? (Ui.English ? $"SIDE 2 ({second.ToUpperInvariant()}) · yellow = current hole · green = captured · orange = error" : $"CARA 2 ({second.ToUpperInvariant()}) · amarillo = barreno actual · verde = capturado · naranja = con error")
                    : (Ui.English ? $"SIDE 2 ({second.ToUpperInvariant()}) CORRECTED: this is how it will be milled" : $"CARA 2 ({second.ToUpperInvariant()}) YA CORREGIDA: así se va a fresar");

        int firstNumber = _cal?.Points.FirstOrDefault()?.Number ?? 4;
        Instructions = Step switch
        {
            1 => Ui.Text("Los barrenos con número son los de CALIBRACIÓN. NO son del diseño: el programa los AGREGA en lugares sin ", "The numbered holes are REGISTRATION holes. They are NOT part of the design: the program ADDS them in areas without ") +
                 Ui.Text("cobre. Se taladran junto con los demás en la cara 1 y, después de voltear la placa, sirven para que la ", "copper. They are drilled with the other holes on side 1 and, after flipping the board, allow the ") +
                 Ui.Text("máquina sepa dónde quedó.\n\n", "machine to determine the board position.\n\n") +
                 Ui.Text("1. Revisa que estén cerca de las esquinas, bien separados y sin estorbar a ningún componente. Para mover ", "1. Check that the holes are near the corners, well separated and clear of any component. To move ") +
                 Ui.Text("uno: clic sobre él lo quita y clic en un lugar libre pone otro. Máximo 4, mínimo 2.\n", "one: click it to remove it, then click a clear area to place another. Maximum 4, minimum 2.\n") +
                 Ui.Text("2. Elige con qué cara empezar y la carpeta donde se guardan los archivos.\n", "2. Choose which side to start with and the folder for saving the files.\n") +
                 Ui.Text("3. Pulsa «Guardar cara 1 y seguir».", "3. Click «Save side 1 and continue»."),
            2 => (Ui.English ? $"1. Secure the board with the {first.ToUpperInvariant()} copper side facing up.\n" : $"1. Sujeta la placa con el cobre {first.ToUpperInvariant()} hacia arriba.\n") +
                 Ui.Text("2. Fija X0 Y0 en la esquina inferior izquierda y Z0 tocando el cobre con la V-bit.\n", "2. Set X0 Y0 at the lower-left corner and set Z0 by touching the copper with the V-bit.\n") +
                 Ui.Text("3. Carga el aislamiento (lista de abajo). En la ventana principal: calibra la altura y pulsa INICIO.\n", "3. Load the isolation file (list below). In the main window: calibrate height and click START.\n") +
                 Ui.Text("4. Cambia a la broca, vuelve a tocar Z0 (solo Z) y corre cada archivo de barrenos. Ahí van incluidos los ", "4. Change to the drill bit, probe Z0 again (Z only) and run each drill file. These include the ") +
                 Ui.Text("barrenos de calibración.\n\n", "registration holes.\n\n") +
                 Ui.Text("⚠ A partir de aquí NO vuelvas a fijar X0 ni Y0, y no cierres el programa ni apagues la máquina hasta ", "⚠ From this point, DO NOT reset X0 or Y0, close the program or switch off the machine until ") +
                 Ui.Text("terminar la cara 2: el cero X/Y tiene que ser el mismo en las dos caras.\n\n", "side 2 is finished: the X/Y zero must be identical for both sides.\n\n") +
                 Ui.Text("Cuando la cara 1 esté fresada y barrenada, pulsa el botón de abajo.", "When side 1 has been milled and drilled, click the button below."),
            3 => Ui.Text("1. Apaga el husillo y sube Z unos centímetros para trabajar cómodo.\n", "1. Switch off the spindle and raise Z a few centimetres to give yourself working clearance.\n") +
                 Ui.Text("2. Suelta la placa y voltéala de IZQUIERDA A DERECHA, como al pasar la hoja de un libro: lo que estaba a la ", "2. Release the board and flip it LEFT TO RIGHT, like turning a page in a book: what was on the ") +
                 Ui.Text("derecha queda a la izquierda; lo de arriba sigue arriba.\n", "right moves to the left; the top stays at the top.\n") +
                 Ui.Text("3. Sujétala más o menos en el mismo lugar y derecha. No tiene que quedar exacta: para eso es la calibración.\n", "3. Clamp it roughly in the same position and square. It does not have to be exact: that is what calibration is for.\n") +
                 Ui.Text("4. Pon la V-bit: su punta sirve de puntero para ubicar los barrenos.\n\n", "4. Install the V-bit: its tip is used as a pointer for locating the holes.\n\n") +
                 Ui.Text("⚠ NO toques X0 ni Y0.\n\n", "⚠ DO NOT change X0 or Y0.\n\n") +
                 Ui.Text("El dibujo muestra cómo debe verse ahora la placa, con los barrenos numerados.", "The drawing shows how the board should look now, with numbered holes."),
            4 => Ui.Text("Vamos a ubicar cada barreno de calibración con la punta de la V-bit (husillo APAGADO). Se empieza por el ", "Locate each registration hole with the V-bit tip (spindle OFF). Start with hole ") +
                 (Ui.English ? $"{firstNumber}, which is on the X0 Y0 side.\n\n" : $"{firstNumber}, que quedó del lado de X0 Y0.\n\n") +
                 Ui.Text("1. Sube Z hasta que la punta libre la placa y las prensas, y pulsa «Ir al barreno».\n", "1. Raise Z until the tip clears the board and clamps, then click «Go to hole».\n") +
                 Ui.Text("2. Baja Z hasta casi tocar y, con pasos de 0.1 y 0.01, centra la punta en el barreno (botones de abajo o ", "2. Lower Z until almost touching, then use 0.1 and 0.01 mm steps to centre the tip in the hole (buttons below or ") +
                 Ui.Text("flechas del teclado; Re Pág / Av Pág mueven Z).\n", "keyboard arrows; Page Up / Page Down move Z).\n") +
                 Ui.Text("3. Pulsa «Capturar». Se selecciona el siguiente barreno.\n", "3. Click «Capture». The next hole is selected.\n") +
                 (Ui.English ? $"4. Click «Go to hole» again: the program calculates its position and raises Z by {LiftMm.ToString("0", Inv)} mm before moving. " : $"4. Pulsa otra vez «Ir al barreno»: el programa ya calcula dónde está y antes de moverse sube Z {LiftMm.ToString("0", Inv)} mm. ") +
                 Ui.Text("Repite hasta capturar todos.\n\n", "Repeat until all holes have been captured.\n\n") +
                 (Ui.English ? $"If a hole has an error greater than {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)} mm, select it in the table (below the drawing), " : $"Si un barreno queda con error mayor a {TwoSidedCalibration.ToleranceMm.ToString("0.00", Inv)} mm, selecciónalo en la tabla (debajo del dibujo), ") +
                 Ui.Text("vuelve a ir, céntralo mejor y captúralo de nuevo.", "go to it again, centre the tip more accurately and recapture it."),
            _ => Ui.Text("Los archivos de la cara 2 ya salieron corregidos con lo que mediste.\n\n", "The side 2 files have now been corrected using your measurements.\n\n") +
                 Ui.Text("1. Con la V-bit, toca Z0 en el cobre de esta cara (solo Z; X0 Y0 siguen igual).\n", "1. With the V-bit, probe Z0 on the copper of this side (Z only; X0 Y0 remain unchanged).\n") +
                 Ui.Text("2. Carga el aislamiento de la cara 2 (lista de abajo). En la ventana principal: calibra la altura y pulsa INICIO. ", "2. Load the side 2 isolation file (list below). In the main window: calibrate height and click START. ") +
                 Ui.Text("La calibración de altura toca primero en X0 Y0: ese punto debe seguir cayendo sobre el cobre.\n", "Height calibration probes X0 Y0 first: that point must still be on the copper.\n") +
                 Ui.Text("3. Para cortar la placa: pon la fresa de contorno, toca Z0 y corre el archivo de contorno.\n\n", "3. To cut out the board: install the outline cutter, probe Z0 and run the outline file.\n\n") +
                 Ui.Text("Si algo no quedó alineado, pulsa «Atrás» para volver a capturar los barrenos y generar de nuevo.", "If anything is misaligned, click «Back» to recapture the holes and regenerate the files."),
        };
        RefreshPoints();
        SceneChanged?.Invoke(refit);
    }

    // ---- pasos 2 y 5: archivos ----

    [RelayCommand]
    private void LoadIntoMachine()
    {
        if (SelectedFile is not { } file) return;
        if (!File.Exists(file.Path))
        {
            NoticeText = Ui.Text("Ese archivo ya no está en la carpeta; regresa y vuelve a generarlo.", "That file is no longer in the folder; go back and regenerate it.");
            return;
        }
        Main.LoadProgramFromPath(file.Path);
        NoticeText = (Ui.English ? $"{file.Name} loaded in the main window." : $"{file.Name} quedó cargado en la ventana principal.");
    }

    // ---- paso 4: captura ----

    [RelayCommand]
    private async Task GoToPointAsync()
    {
        if (_cal == null || SelectedPoint is not { } row) return;
        var m = Main.Machine;
        if (!m.IsConnected)
        {
            NoticeText = Ui.Text("Conecta la máquina en la ventana principal.", "Connect the machine in the main window.");
            return;
        }
        NoticeText = "";
        var (x, y) = _cal.Predict(row.Index);
        // después de una captura la punta está pegada a la placa: primero sube
        double? z = _liftZ is double lift && m.Zmm < lift - 0.001 ? lift : null;
        await m.MoveToAsync(x, y, z, false);
    }

    [RelayCommand]
    private void Capture()
    {
        if (_cal == null || SelectedPoint is not { } row) return;
        var m = Main.Machine;
        if (!m.IsConnected)
        {
            NoticeText = Ui.Text("Conecta la máquina en la ventana principal.", "Connect the machine in the main window.");
            return;
        }
        // a medio camino la posición todavía no es la del barreno
        if (GoToPointCommand.IsRunning || m.Status is not (MachineStatus.Inactivo or MachineStatus.Detenido
                or MachineStatus.Terminado or MachineStatus.Pausado))
        {
            NoticeText = Ui.Text("La máquina se está moviendo: espera a que se detenga y captura entonces.", "The machine is moving: wait until it stops, then capture.");
            return;
        }
        double x = m.Xmm, y = m.Ymm;
        for (int i = 0; i < _cal.Points.Count; i++)
        {
            var other = _cal.Points[i];
            if (i != row.Index && other.IsCaptured && double.Hypot(other.MeasuredX - x, other.MeasuredY - y) < 1.0)
            {
                NoticeText = (Ui.English ? $"The machine is over the point already captured as hole {other.Number}. " : $"La máquina está sobre el punto que ya se capturó como barreno {other.Number}. ") +
                             (Ui.English ? $"Move it to hole {row.Number}." : $"Muévela al barreno {row.Number}.");
                return;
            }
        }
        var (px, py) = _cal.Predict(row.Index);
        bool far = _cal.CapturedCount >= 2 && !_cal.Points[row.Index].IsCaptured && double.Hypot(px - x, py - y) > 3.0;

        _cal.Capture(row.Index, x, y);
        _liftZ = m.Zmm + LiftMm;
        NoticeText = far
            ? (Ui.English ? $"Warning: hole {row.Number} was captured {double.Hypot(px - x, py - y).ToString("0.0", Inv)} mm from its expected position. " : $"Ojo: el barreno {row.Number} se capturó a {double.Hypot(px - x, py - y).ToString("0.0", Inv)} mm de donde se esperaba. ") +
              Ui.Text("Revisa que sea el barreno correcto.", "Check that this is the correct hole.")
            : "";

        Regenerate(resetCalibration: false);
        RefreshPoints();
        // el siguiente sin capturar; si ya están todos, el de más error cuando pasa del límite
        int next = _cal.NextIndex;
        if (next < 0 && !_cal.WithinTolerance) next = _cal.WorstIndex;
        if (next >= 0) SelectedPoint = Points[next];
        UpdateButtonTexts();
        SaveSession();
        SceneChanged?.Invoke(false);
    }

    [RelayCommand]
    private void ClearCaptures()
    {
        if (_cal == null) return;
        _cal.ClearAll();
        _liftZ = null;
        NoticeText = "";
        Regenerate(resetCalibration: false);
        RefreshPoints();
        SelectedPoint = Points.FirstOrDefault();
        SaveSession();
        SceneChanged?.Invoke(false);
    }

    // ---- sesión guardada ----

    private sealed class SessionHole
    {
        public double X { get; set; }
        public double Y { get; set; }
        public double Diameter { get; set; }
    }

    private sealed class SessionMeasure
    {
        public int Number { get; set; }
        public double X { get; set; }
        public double Y { get; set; }
    }

    private sealed class Session
    {
        public string BoardName { get; set; } = "";
        public int FirstFaceIndex { get; set; }
        public bool Rotated { get; set; }
        public int Step { get; set; } = 1;
        public List<SessionHole> Holes { get; set; } = new();
        public List<SessionMeasure> Measured { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private string SessionPath => Path.Combine(OutputFolder, _board.Name + "_2caras_sesion.json");

    private void SaveSession()
    {
        if (Step < 2 || First == null || !Directory.Exists(OutputFolder)) return;
        try
        {
            var s = new Session
            {
                BoardName = _board.Name,
                FirstFaceIndex = FirstFaceIndex,
                Rotated = First.Rotated,
                Step = Step,
                Holes = _chosen.Select(h => new SessionHole { X = h.X, Y = h.Y, Diameter = h.Diameter }).ToList(),
                Measured = _cal?.Points.Where(p => p.IsCaptured)
                    .Select(p => new SessionMeasure { Number = p.Number, X = p.MeasuredX, Y = p.MeasuredY }).ToList() ?? new(),
            };
            File.WriteAllText(SessionPath, JsonSerializer.Serialize(s, JsonOptions));
        }
        catch (Exception)
        {
            // sin permisos en la carpeta: la sesión solo vive mientras la ventana esté abierta
        }
    }

    /// <summary>Retoma la sesión guardada junto a los .nc, si es de esta misma placa.</summary>
    private bool TryRestoreSession()
    {
        try
        {
            if (!Directory.Exists(OutputFolder) || !File.Exists(SessionPath)) return false;
            var s = JsonSerializer.Deserialize<Session>(File.ReadAllText(SessionPath), JsonOptions);
            if (s == null || s.BoardName != _board.Name || s.Step < 2 || s.Step > 5) return false;

            // una sesión vieja (sin diámetro) usaba barrenos del diseño: ya no vale
            if (s.Holes.Count < 2 || s.Holes.Any(h => h.Diameter <= 0)) return false;
            var chosen = s.Holes.Select(h => new DrillHole(h.X, h.Y, h.Diameter)).ToList();

            _restoring = true;
            CalDiameterMm = chosen[0].Diameter;
            FirstFaceIndex = s.FirstFaceIndex == 1 ? 1 : 0;
            _chosen = chosen;
            Regenerate(resetCalibration: true);
            if (First == null || _cal == null || First.Rotated != s.Rotated)
            {
                _restoring = false;
                return false; // otra orientación: las medidas ya no corresponden
            }
            foreach (var m in s.Measured)
            {
                int i = _cal.Points.ToList().FindIndex(p => p.Number == m.Number);
                if (i >= 0) _cal.Capture(i, m.X, m.Y);
            }
            int step = s.Step;
            if (step == 5 && !_cal.IsUsable) step = 4;
            Regenerate(resetCalibration: false);
            // los archivos del paso se vuelven a escribir: salen idénticos
            if (First != null) SaveFiles(First);
            if (step == 5 && Second != null) SaveFiles(Second);
            Step = step;
            _restoring = false;
            int next = _cal.NextIndex;
            if (next < 0 && !_cal.WithinTolerance) next = _cal.WorstIndex;
            if (next >= 0) SelectedPoint = Points[next];
            NoticeText = (Ui.English ? $"The saved session for this board has been resumed (step {step}). Captured holes are only valid if neither " : $"Se retomó la sesión guardada de esta placa (paso {step}). Los barrenos capturados solo valen si no se movió ") +
                         Ui.Text("la placa ni el cero X/Y; si no es así, pulsa «Empezar de nuevo».", "the board nor the X/Y zero has moved; otherwise click «Start again».");
            return true;
        }
        catch (Exception)
        {
            _restoring = false;
            return false;
        }
    }
}
