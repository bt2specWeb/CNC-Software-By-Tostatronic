using Tostatronic.Cnc.Cam.Board;
using Tostatronic.Cnc.Cam.Jobs;
using Tostatronic.Cnc.Core.GCode;

namespace Tostatronic.Cnc.Tests;

// Keep the ordinary test suite independent of external KiCad installations.
public sealed class KiCadIntegrationFactAttribute : FactAttribute
{
    public KiCadIntegrationFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("TOSTATONIC_KICAD_E2E") != "1")
            Skip = "Set TOSTATONIC_KICAD_E2E=1 to test the installed KiCad CLI.";
    }
}

public class KiCadImportTests
{
    [Fact]
    public void ExportArgumentsUseSameAbsoluteMetricOriginAndKeepPathsIntact()
    {
        const string pcb = "C:/My boards/drill mask PCB.kicad_pcb";
        const string dir = "C:/Temp/My output/";
        var gerber = KiCadExport.GerberArguments(pcb, dir);
        var drill = KiCadExport.DrillArguments(pcb, dir);
        Assert.Equal(pcb, gerber[^1]);
        Assert.Equal(pcb, drill[^1]);
        Assert.Contains(dir, gerber);
        Assert.Contains(dir, drill);
        Assert.Contains("F.Cu,B.Cu,Edge.Cuts", gerber);
        Assert.DoesNotContain("--use-drill-file-origin", gerber);
        Assert.Contains("absolute", drill);
        Assert.Contains("mm", drill);
        Assert.Contains("decimal", drill);
        Assert.DoesNotContain("--excellon-mirror-y", drill);
    }

    [KiCadIntegrationFact]
    public async Task RealKiCadExportGeneratesAndParsesBothFacesDrillAndContour()
    {
        string cli = KiCadExport.FindCli() ?? throw new InvalidOperationException("KiCad CLI not installed.");
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "tests", "fixtures", "KiCadImport.kicad_pcb")))
            root = root.Parent;
        Assert.NotNull(root);
        string fixture = Path.Combine(root!.FullName, "tests", "fixtures", "KiCadImport.kicad_pcb");

        string inputFolder = Path.Combine(Path.GetTempPath(), "KiCad-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(inputFolder);
        string pcb = Path.Combine(inputFolder, "drill mask PCB.kicad_pcb");
        File.Copy(fixture, pcb);
        try
        {
            string exports;
            using (var session = await KiCadExport.ExportAsync(cli, pcb))
            {
                exports = session.Folder;
                var board = session.LoadBoard();
                Assert.False(board.OutlineSynthetic);
                Assert.InRange(board.WidthMm, 19.99, 20.01);
                Assert.InRange(board.HeightMm, 9.99, 10.01);
                Assert.True(board.TopHasTraces);
                Assert.True(board.BottomHasTraces);
                var hole = Assert.Single(board.Drills);
                Assert.InRange(hole.X, 21.99, 22.01);
                Assert.InRange(hole.Y, -15.01, -14.99);
                Assert.InRange(hole.Diameter, 0.79, 0.81);
                foreach (var face in new[] { BoardFace.Top, BoardFace.Bottom })
                {
                    var result = CamGenerator.Generate(board, face, new CamPreset());
                    Assert.True(result.FitsMachine);
                    Assert.NotEmpty(result.Isolation);
                    Assert.Equal(1, result.DrillCount);
                    Assert.NotEmpty(result.Contour);
                    Assert.Contains(result.Files, f => f.FileName.Contains("_1_"));
                    Assert.Contains(result.Files, f => f.FileName.Contains("_2_"));
                    Assert.Contains(result.Files, f => f.FileName.Contains("_3_"));
                    foreach (var file in result.Files)
                    {
                        var program = GCodeProgram.FromText(file.Content, file.FileName);
                        Assert.NotEmpty(program.Lines);
                        Assert.True(double.IsFinite(program.MaxX) && double.IsFinite(program.MaxY));
                        Assert.Contains("M5", file.Content);
                    }
                }
            }
            Assert.False(Directory.Exists(exports));
            Assert.Equal(File.ReadAllText(fixture), File.ReadAllText(pcb));
        }
        finally { Directory.Delete(inputFolder, recursive: true); }
    }
}
