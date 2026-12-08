using Tostatronic.Cnc.Core.Machine;

namespace Tostatronic.Cnc.App;

/// <summary>UI-only language selection. Restart to change language in this preview.</summary>
internal static class Ui
{
    internal static bool English => LanguageSettings.English;

    internal static string Text(string spanish, string english) => English ? english : spanish;

    internal static string Status(MachineStatus status) => !English ? status.Texto() : status switch
    {
        MachineStatus.SinConexion => "disconnected",
        MachineStatus.Inactivo => "machine ready",
        MachineStatus.Jog => "moving",
        MachineStatus.Ejecutando => "running",
        MachineStatus.Pausado => "paused",
        MachineStatus.Detenido => "stopped",
        MachineStatus.Terminado => "finished",
        MachineStatus.Regresando => "returning to position",
        MachineStatus.YendoACero => "going to zero",
        MachineStatus.EsperandoHerramienta => "tool change",
        MachineStatus.Calibrando => "calibrating height",
        MachineStatus.Alarma => "ALARM · unlock",
        _ => status.ToString(),
    };
}
