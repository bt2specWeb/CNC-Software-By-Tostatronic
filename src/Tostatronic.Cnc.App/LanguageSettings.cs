using System.IO;

namespace Tostatronic.Cnc.App;

/// <summary>Application presentation preference only; no machine configuration is changed.</summary>
internal static class LanguageSettings
{
    private static string PreferenceFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TostatronicCNC", "ui-language.txt");
    internal static bool English { get; private set; } = true;

    internal static void Initialize()
    {
        var requested = Environment.GetEnvironmentVariable("TOSTATRONIC_UI_LANGUAGE");
        if (!IsValid(requested))
        {
            try { requested = File.Exists(PreferenceFile) ? File.ReadAllText(PreferenceFile).Trim() : null; }
            catch (IOException) { requested = null; }
            catch (UnauthorizedAccessException) { requested = null; }
        }
        English = !string.Equals(requested, "es", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsValid(string? language) =>
        string.Equals(language, "en", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(language, "es", StringComparison.OrdinalIgnoreCase);

    internal static void SaveForNextLaunch(bool english)
    {
        var path = PreferenceFile;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, english ? "en" : "es");
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
