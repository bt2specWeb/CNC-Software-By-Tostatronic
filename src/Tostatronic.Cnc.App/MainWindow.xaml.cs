using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Tostatronic.Cnc.Core.GCode;
using Tostatronic.Cnc.Core.Leveling;
using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    public MainWindow()
    {
        InitializeComponent();
        _vm = new MainViewModel();
        DataContext = _vm;
        LanguageChoice.ItemsSource = new[] { "English", "Español" };
        LanguageChoice.SelectedIndex = LanguageSettings.English ? 0 : 1;
        _vm.ConsoleScrollRequested += () =>
        {
            if (ConsoleList.Items.Count > 0)
                ConsoleList.ScrollIntoView(ConsoleList.Items[^1]);
        };
        _vm.ProgramChanged += RebuildJobView;
        _viewTimer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(120) };
        _viewTimer.Tick += (_, _) => RefreshJobView();
        _viewTimer.Start();
        Loaded += (_, _) =>
        {
            HandleStartupArgs(App.StartupArgs);
            Updater.Check();
        };
    }

    // ---- vista en vivo de la trayectoria ----

    private readonly DispatcherTimer _viewTimer;
    private ToolpathModel? _toolpath;
    private LevelingMap? _probeMap;
    private List<Point>? _probePoints;

    /// <summary>Reconstruye la trayectoria dibujada a partir del programa cargado.</summary>
    private void RebuildJobView()
    {
        var program = _vm.Machine.Program;
        try { _toolpath = program != null ? ToolpathModel.Build(program) : null; }
        catch (Exception) { _toolpath = null; }
        JobView.SetModel(_toolpath);
        RefreshJobView();
    }

    /// <summary>Avance del trabajo, posición de la herramienta y puntos de calibración (≈8 veces por segundo).</summary>
    private void RefreshJobView()
    {
        var m = _vm.Machine;
        JobView.SetTool(m.Xmm, m.Ymm, m.IsConnected);

        int done = 0;
        if (_toolpath != null && m.Job is { IsStarted: true } job && ReferenceEquals(job.Program, m.Program))
            done = job.IsFinished ? _toolpath.Segments.Count : _toolpath.DoneCountFor(job.CurrentSourceLine - 1);
        JobView.SetProgress(done);

        // puntos de sondeo: los de la calibración en curso/pausada o los del mapa ya medido
        var map = m.CalibrationMap ?? m.Leveling;
        if (!ReferenceEquals(map, _probeMap))
        {
            _probeMap = map;
            _probePoints = null;
            if (map != null)
            {
                var s = m.Settings;
                _probePoints = new List<Point>();
                if (map.ProbePoints.Count > 0)
                {
                    foreach (var p in map.ProbePoints)
                        _probePoints.Add(new Point(s.MmFromSteps(Axis.X, p.XSteps), s.MmFromSteps(Axis.Y, p.YSteps)));
                }
                else
                {
                    // mapa cargado de archivo: solo trae las posiciones medidas
                    foreach (var cell in map.Offsets.Keys)
                        if (map.TryGetSamplePosition(cell, out long x, out long y))
                            _probePoints.Add(new Point(s.MmFromSteps(Axis.X, x), s.MmFromSteps(Axis.Y, y)));
                }
            }
        }
        int probed = _probePoints == null ? 0
            : m.CalibrationMap != null ? m.CalibrationDone
            : _probePoints.Count;
        JobView.SetProbePoints(_probePoints, probed);
    }

    private void HandleStartupArgs(string[] args)
    {
        if (args.Length == 0) return;
        if (args[0].Equals("--repaso", StringComparison.OrdinalIgnoreCase))
        {
            var w = new RepasoWindow(_vm) { Owner = this };
            w.Show();
            if (args.Length > 1 && File.Exists(args[1]))
                w.LoadFromText(File.ReadAllText(args[1]), Path.GetFileName(args[1]), Path.GetFullPath(args[1]));
        }
        else if (args[0].Equals("--gerber", StringComparison.OrdinalIgnoreCase))
        {
            var w = new CamWindow(_vm) { Owner = this };
            w.Show();
            if (args.Length > 1 && (File.Exists(args[1]) || Directory.Exists(args[1])))
                w.OpenPath(Path.GetFullPath(args[1]));
        }
        else if (File.Exists(args[0]))
        {
            _vm.LoadProgramFromPath(Path.GetFullPath(args[0]));
        }
    }

    private static (Axis Axis, int Dir)? ParseJogTag(object? tag) => (tag as string) switch
    {
        "X+" => (Axis.X, +1),
        "X-" => (Axis.X, -1),
        "Y+" => (Axis.Y, +1),
        "Y-" => (Axis.Y, -1),
        "Z+" => (Axis.Z, +1),
        "Z-" => (Axis.Z, -1),
        _ => null,
    };

    private void Jog_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button b && ParseJogTag(b.Tag) is { } j)
            _vm.JogPress(j.Axis, j.Dir);
    }

    private void Jog_Up(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button b && ParseJogTag(b.Tag) is { } j)
            _vm.JogRelease(j.Axis);
    }

    private void Jog_Leave(object sender, MouseEventArgs e)
    {
        if (sender is Button b && ParseJogTag(b.Tag) is { } j)
            _vm.JogRelease(j.Axis);
    }

    private void Step_Checked(object sender, RoutedEventArgs e)
    {
        if (_vm == null) return;
        if (sender is RadioButton rb)
        {
            string tag = rb.Tag as string ?? "";
            _vm.JogStepMm = tag.Length == 0
                ? null
                : double.Parse(tag, CultureInfo.InvariantCulture);
        }
    }

    private void Ports_DropDownOpened(object? sender, EventArgs e) => _vm.RefreshPortsCommand.Execute(null);

    private static (Axis Axis, int Dir)? KeyToJog(Key key) => key switch
    {
        Key.Left => (Axis.X, -1),
        Key.Right => (Axis.X, +1),
        Key.Up => (Axis.Y, +1),
        Key.Down => (Axis.Y, -1),
        Key.PageUp => (Axis.Z, +1),
        Key.PageDown => (Axis.Z, -1),
        _ => null,
    };

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox or ComboBox) return;
        if (KeyToJog(e.Key) is not { } j) return;
        e.Handled = true;
        if (!e.IsRepeat)
            _vm.JogPress(j.Axis, j.Dir);
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (KeyToJog(e.Key) is not { } j) return;
        e.Handled = true;
        _vm.JogRelease(j.Axis);
    }

    private void OpenCam_Click(object sender, RoutedEventArgs e)
    {
        new CamWindow(_vm) { Owner = this }.Show();
    }

    private void OpenRepaso_Click(object sender, RoutedEventArgs e)
    {
        new RepasoWindow(_vm) { Owner = this }.Show();
    }

    private void SaveLanguage_Click(object sender, RoutedEventArgs e)
    {
        // Saving a preference does not restart the app or change a running controller.
        if (_vm.Machine.IsConnected || LanguageChoice.SelectedIndex < 0) return;
        try
        {
            LanguageSettings.SaveForNextLaunch(LanguageChoice.SelectedIndex == 0);
            MessageBox.Show(this,
                Ui.Text("Idioma guardado. Cierra y vuelve a abrir la aplicación para aplicarlo.",
                        "Language saved. Close and reopen the application to apply it."),
                "Language / Idioma", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, Ui.Text("No se pudo guardar el idioma: ", "Could not save language: ") + ex.Message,
                "Language / Idioma", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _viewTimer.Stop();
        _vm.Shutdown();
    }
}
