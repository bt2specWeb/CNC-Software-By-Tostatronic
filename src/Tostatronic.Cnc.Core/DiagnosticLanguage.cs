namespace Tostatronic.Cnc.Core;

/// <summary>Presentation language for diagnostics only. The default preserves the original
/// Spanish messages for existing library consumers, command-line tools and tests.</summary>
public static class DiagnosticLanguage
{
    public static bool English { get; set; }

    public static string Text(string spanish, string english) => English ? english : spanish;
}
