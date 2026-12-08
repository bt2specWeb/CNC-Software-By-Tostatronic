using System.Text.Json;
using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Jobs;
using Tostatronic.Cnc.Core;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.Tests;

// DiagnosticLanguage is process-wide. Run these tests without other test
// collections in parallel, and always restore the original setting.
[CollectionDefinition("Localisation", DisableParallelization = true)]
public class LocalisationCollection { }

[Collection("Localisation")]
public class LocalisationTests
{
    [Fact]
    public void AlarmAndPresetDisplayDoNotChangeStoredPreset()
    {
        bool previous = DiagnosticLanguage.English;
        try
        {
            DiagnosticLanguage.English = false;
            var preset = new CamPreset();
            string stored = JsonSerializer.Serialize(preset);
            Assert.Contains("límite físico", GrblMessages.Alarm(1));
            Assert.Equal(preset.Name, preset.DisplayName);

            DiagnosticLanguage.English = true;
            Assert.Contains("hard limit", GrblMessages.Alarm(1));
            Assert.Contains("probe did not touch", GrblMessages.Alarm(5));
            Assert.Contains("effective width", preset.DisplayName);
            Assert.Equal(stored, JsonSerializer.Serialize(preset));
            Assert.Equal("Custom", new CamPreset { Name = "Custom" }.DisplayName);
        }
        finally { DiagnosticLanguage.English = previous; }
    }

    [Fact]
    public void LocalisationPreservesGeneratedCommandsAndFileNames()
    {
        bool previous = DiagnosticLanguage.English;
        string dir = Path.Combine(Path.GetTempPath(), "localisation-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            File.WriteAllText(Path.Combine(dir, "board.GTL"), """
                %FSLAX34Y34*%
                %MOMM*%
                %ADD10C,1.000000*%
                G01*
                %LPD*%
                D10*
                X100000Y100000D02*
                X200000Y100000D01*
                M02*
                """);
            var p = new CamPreset();
            var o = new CamOptions();
            DiagnosticLanguage.English = false;
            var es = CamGenerator.Generate(BoardLoader.LoadFolder(dir), BoardFace.Top, p, o);
            string esReport = CamReport.Build(es, p, o, null);
            DiagnosticLanguage.English = true;
            var en = CamGenerator.Generate(BoardLoader.LoadFolder(dir), BoardFace.Top, p, o);
            string enReport = CamReport.Build(en, p, o, null);
            Assert.NotEmpty(es.Files);
            Assert.Equal(es.Files.Select(f => f.FileName).ToArray(),
                         en.Files.Select(f => f.FileName).ToArray());
            Assert.Equal(es.FitsMachine, en.FitsMachine);
            Assert.Equal(es.Warnings.Count, en.Warnings.Count);
            Assert.Equal(CamReport.FileNameFor(es), CamReport.FileNameFor(en));
            for (int i = 0; i < es.Files.Count; i++)
                Assert.Equal(Commands(es.Files[i].Content), Commands(en.Files[i].Content));
            Assert.Contains("reporte de validación", esReport);
            Assert.Contains("validation report", enReport);
            Assert.Contains("WARNINGS", enReport);
        }
        finally
        {
            DiagnosticLanguage.English = previous;
            Directory.Delete(dir, recursive: true);
        }
    }

    private static string[] Commands(string text) => text.Split('\n')
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !(l.StartsWith("(") && l.EndsWith(")")))
        .ToArray();
}
