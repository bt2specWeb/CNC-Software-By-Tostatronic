using System.Reflection;
using System.Windows;
using AutoUpdaterDotNET;

namespace Tostatronic.Cnc.App;

/// <summary>
/// Actualización por internet con AutoUpdater.NET: al abrir consulta el XML de la última versión publicada en
/// GitHub Releases y, si es mayor que la instalada, ofrece descargar e instalar el instalador nuevo.
/// Sin internet, o si todavía no hay ninguna versión publicada, el programa abre normal.
/// </summary>
internal static class Updater
{
    /// <summary>"latest" siempre apunta a la versión más reciente publicada (ver installer/publicar.ps1).</summary>
    public const string UpdateXmlUrl =
        "https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic/releases/latest/download/tostatronic-cnc.xml";

    public static Version InstalledVersion =>
        Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0, 0, 0);

    public static void Check()
    {
        var url = UpdateXmlUrl;
#if DEBUG
        // Al correr desde el código no se ofrece el instalador, salvo que se esté probando la actualización.
        var test = Environment.GetEnvironmentVariable("TOSTATRONIC_CNC_UPDATE_XML");
        if (string.IsNullOrWhiteSpace(test)) return;
        url = test;
#endif
        try
        {
            // El instalador es por usuario (sin permisos de administrador).
            AutoUpdater.RunUpdateAsAdmin = false;
            AutoUpdater.ShowSkipButton = true;
            AutoUpdater.ShowRemindLaterButton = true;
            AutoUpdater.HttpUserAgent = "TostatronicCNC-AutoUpdater";
            AutoUpdater.AppTitle = "Tostatronic PCB CNC";
            AutoUpdater.InstalledVersion = InstalledVersion;
            // Cerrar bien el programa para que el instalador pueda reemplazar los archivos.
            AutoUpdater.ApplicationExitEvent += () =>
                Application.Current.Dispatcher.Invoke(() => Application.Current.Shutdown());
            AutoUpdater.Start(url);
        }
        catch
        {
            // Buscar actualizaciones nunca debe impedir que el programa abra.
        }
    }
}
