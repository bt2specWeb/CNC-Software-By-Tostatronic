using System.Diagnostics;
using Tostatronic.Cnc.Core;

namespace Tostatronic.Cnc.Cam.Board;

/// <summary>Exports a saved KiCad board using the installed official CLI. Owns only its temporary files.</summary>
public sealed class KiCadExport : IDisposable
{
    private readonly string _root;
    public string Folder { get; }
    public string BoardPath { get; }

    private KiCadExport(string root, string folder, string pcb)
    {
        _root = root;
        Folder = folder;
        BoardPath = pcb;
    }

    public static string? FindCli()
    {
        var configured = Environment.GetEnvironmentVariable("KICAD_CLI");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured))
            return Path.GetFullPath(configured);
        string exe = OperatingSystem.IsWindows() ? "kicad-cli.exe" : "kicad-cli";
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string candidate = Path.Combine(dir.Trim().Trim('"'), exe);
            if (File.Exists(candidate)) return Path.GetFullPath(candidate);
        }
        if (!OperatingSystem.IsWindows()) return null;
        var candidates = new List<(Version Version, string Path)>();
        foreach (var baseDir in new[] { Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                                       Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86) }.Distinct())
        {
            if (string.IsNullOrEmpty(baseDir)) continue;
            string root = Path.Combine(baseDir, "KiCad");
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root).Prepend(root))
                {
                    string path = Path.Combine(dir, "bin", exe);
                    if (File.Exists(path))
                        candidates.Add((Version.TryParse(Path.GetFileName(dir), out var v) ? v : new Version(0, 0), path));
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return candidates.OrderByDescending(c => c.Version).Select(c => c.Path).FirstOrDefault();
    }

    public static string[] GerberArguments(string pcb, string output) =>
        new[] { "pcb", "export", "gerbers", "--output", output, "--layers", "F.Cu,B.Cu,Edge.Cuts", "--no-x2", pcb };

    public static string[] DrillArguments(string pcb, string output) =>
        new[] { "pcb", "export", "drill", "--output", output, "--format", "excellon", "--drill-origin", "absolute",
                "--excellon-units", "mm", "--excellon-zeros-format", "decimal", "--excellon-oval-format", "alternate",
                "--excellon-separate-th", pcb };

    public static async Task<KiCadExport> ExportAsync(string cli, string pcb, CancellationToken cancellationToken = default)
    {
        pcb = Path.GetFullPath(pcb);
        if (!File.Exists(pcb) || !string.Equals(Path.GetExtension(pcb), ".kicad_pcb", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException(DiagnosticLanguage.Text("Selecciona una placa .kicad_pcb válida.", "Select a valid .kicad_pcb board."));
        if (!File.Exists(cli))
            throw new FileNotFoundException(DiagnosticLanguage.Text("No se encontró kicad-cli.", "kicad-cli was not found."), cli);
        cli = Path.GetFullPath(cli);

        string root = Path.Combine(Path.GetTempPath(), "Tostatronic-KiCad-" + Guid.NewGuid().ToString("N"));
        string folder = Path.Combine(root, Path.GetFileNameWithoutExtension(pcb));
        var session = new KiCadExport(root, folder, pcb);
        try
        {
            string raw = Path.Combine(root, "raw");
            // Keep raw output separate even if the user's board is named "raw".
            raw += "-" + Guid.NewGuid().ToString("N");
            Directory.CreateDirectory(raw);
            Directory.CreateDirectory(folder);
            // KiCad can write a .kicad_prl beside its input. Export a snapshot, not the original project.
            string input = Path.Combine(root, "input-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(input);
            string snapshot = Path.Combine(input, Path.GetFileName(pcb));
            File.Copy(pcb, snapshot);
            string project = Path.ChangeExtension(pcb, ".kicad_pro");
            if (File.Exists(project))
                File.Copy(project, Path.ChangeExtension(snapshot, ".kicad_pro"));
            string output = raw + Path.DirectorySeparatorChar;
            await RunAsync(cli, GerberArguments(snapshot, output), cancellationToken).ConfigureAwait(false);
            await RunAsync(cli, DrillArguments(snapshot, output), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();

            // Strip the board name before the legacy filename classifier sees these files.
            // Names containing e.g. "drill", "mask" or "fab" otherwise misclassify copper.
            int drillIndex = 0;
            foreach (string file in Directory.EnumerateFiles(raw))
            {
                string name = Path.GetFileNameWithoutExtension(file);
                string ext = Path.GetExtension(file).ToLowerInvariant();
                string? normalized = null;
                if (name.EndsWith("-F_Cu", StringComparison.OrdinalIgnoreCase)) normalized = "F_Cu.gbr";
                else if (name.EndsWith("-B_Cu", StringComparison.OrdinalIgnoreCase)) normalized = "B_Cu.gbr";
                else if (name.EndsWith("-Edge_Cuts", StringComparison.OrdinalIgnoreCase)) normalized = "Edge_Cuts.gbr";
                else if (ext == ".drl") normalized = $"drill-{++drillIndex}.drl";
                if (normalized != null) File.Copy(file, Path.Combine(folder, normalized));
            }
            foreach (string name in new[] { "F_Cu.gbr", "B_Cu.gbr", "Edge_Cuts.gbr" })
                if (!File.Exists(Path.Combine(folder, name)))
                    throw new InvalidDataException(DiagnosticLanguage.Text("Falta la capa exportada: ", "Missing exported layer: ") + name);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    public BoardModel LoadBoard(BoardLoadOptions? options = null)
    {
        var board = BoardLoader.LoadFolder(Folder, options);
        if (board.CopperTop == null || board.CopperBottom == null)
            throw new InvalidDataException(DiagnosticLanguage.Text("No se pudieron leer las capas de cobre de KiCad.",
                "Could not read both exported KiCad copper layers."));
        if (board.OutlineSynthetic)
            throw new InvalidDataException(DiagnosticLanguage.Text("La placa necesita un contorno Edge.Cuts cerrado.",
                "The PCB needs a closed Edge.Cuts outline."));
        return board;
    }

    private static async Task RunAsync(string cli, string[] arguments, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(cli)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string arg in arguments) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start kicad-cli.");
        Task<string> stdout = process.StandardOutput.ReadToEndAsync();
        Task<string> stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            string output = (await stdout.ConfigureAwait(false) + "\n" + await stderr.ConfigureAwait(false)).Trim();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"kicad-cli {arguments[2]} ({process.ExitCode}): {output[..Math.Min(output.Length, 4000)]}");
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
            await process.WaitForExitAsync().ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("KiCad export exceeded five minutes.");
        }
    }

    public void Dispose()
    {
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
