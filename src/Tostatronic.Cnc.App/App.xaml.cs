using System.Windows;

namespace Tostatronic.Cnc.App;

public partial class App : Application
{
    /// <summary>Argumentos de la línea de comandos: un .nc lo carga en la máquina; "--repaso archivo.nc" abre el repaso de pistas.</summary>
    public static string[] StartupArgs { get; private set; } = Array.Empty<string>();

    protected override void OnStartup(StartupEventArgs e)
    {
        StartupArgs = e.Args;
        LanguageSettings.Initialize();
        Tostatronic.Cnc.Core.DiagnosticLanguage.English = LanguageSettings.English;
        if (!LanguageSettings.English)
        {
            Resources.MergedDictionaries[0] = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/Localization/Strings.es.xaml", UriKind.Absolute)
            };
        }
        base.OnStartup(e);
    }
}
