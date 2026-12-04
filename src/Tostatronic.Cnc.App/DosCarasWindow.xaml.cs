using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Jobs;
using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.App;

/// <summary>
/// Asistente "PCB de dos caras": lleva paso a paso de la cara 1 al volteo, la captura de los
/// barrenos de calibración con la máquina y la cara 2 corregida. La ventana principal sigue
/// disponible para calibrar altura y correr cada archivo.
/// </summary>
public partial class DosCarasWindow : Window
{
    private readonly DosCarasViewModel _vm;
    private readonly DispatcherTimer _timer;
    private double? _jogStepMm = 0.1;

    public DosCarasWindow(MainViewModel main, BoardModel board, CamPreset preset, CamOptions options, string outputFolder)
    {
        InitializeComponent();
        _vm = new DosCarasViewModel(main, board, preset, options, outputFolder);
        DataContext = _vm;
        _vm.SceneChanged += refit => Dispatcher.BeginInvoke(() => RenderScene(refit));
        _vm.CloseRequested += Close;
        View.PointClicked += p => _vm.ClickAt(p.X, p.Y);
        RenderScene(true);

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(150) };
        _timer.Tick += (_, _) =>
        {
            var m = _vm.Main.Machine;
            View.SetTool(m.Xmm, m.Ymm, m.IsConnected);
        };
        _timer.Start();
    }

    private void RenderScene(bool refit) =>
        View.SetScene(_vm.Shown, _vm.Preset, _vm.Step == 1, _vm.Markers, refit);

    private void Window_Closed(object? sender, EventArgs e)
    {
        _timer.Stop();
        _vm.Main.Machine.StopAllJog();
    }

    // ---- control manual (igual que en la ventana principal, con su propio paso) ----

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

    private void JogPress(Axis axis, int dir)
    {
        var m = _vm.Main.Machine;
        if (_jogStepMm is double mm)
            _ = m.JogStepAsync(axis, dir, mm);
        else
            m.StartJog(axis, dir);
    }

    private void JogRelease(Axis axis)
    {
        if (_jogStepMm == null)
            _vm.Main.Machine.StopJog(axis);
    }

    private void Jog_Down(object sender, MouseButtonEventArgs e)
    {
        if (sender is Button b && ParseJogTag(b.Tag) is { } j)
            JogPress(j.Axis, j.Dir);
    }

    private void Jog_Up(object sender, MouseEventArgs e)
    {
        if (sender is Button b && ParseJogTag(b.Tag) is { } j)
            JogRelease(j.Axis);
    }

    private void Step_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is RadioButton rb)
        {
            string tag = rb.Tag as string ?? "";
            _jogStepMm = tag.Length == 0 ? null : double.Parse(tag, CultureInfo.InvariantCulture);
        }
    }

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
        if (_vm.Step != 4) return; // el teclado solo mueve la máquina mientras se capturan barrenos
        if (Keyboard.FocusedElement is TextBox or ComboBox) return;
        if (KeyToJog(e.Key) is not { } j) return;
        e.Handled = true;
        if (!e.IsRepeat)
            JogPress(j.Axis, j.Dir);
    }

    private void Window_PreviewKeyUp(object sender, KeyEventArgs e)
    {
        if (_vm.Step != 4) return;
        if (KeyToJog(e.Key) is not { } j) return;
        e.Handled = true;
        JogRelease(j.Axis);
    }
}
