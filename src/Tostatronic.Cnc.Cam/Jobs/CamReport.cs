using Tostatronic.Cnc.Core;
using System.Globalization;
using System.Text;
using Tostatronic.Cnc.Cam.Board;

namespace Tostatronic.Cnc.Cam.Jobs;

/// <summary>Reporte de validación en texto: lo que se ve en pantalla, para dejarlo junto a los .nc.</summary>
public static class CamReport
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string FileNameFor(CamResult r) => r.BoardName + "_reporte.txt";

    public static string Build(CamResult r, CamPreset p, CamOptions o, string? source)
    {
        var sb = new StringBuilder();
        sb.AppendLine((DiagnosticLanguage.English ? $"{r.BoardName} - validation report ({DateTime.Now:yyyy-MM-dd HH:mm})" : $"{r.BoardName} - reporte de validación ({DateTime.Now:yyyy-MM-dd HH:mm})"));
        if (source != null) sb.AppendLine((DiagnosticLanguage.English ? $"Source: {source}" : $"Fuente: {source}"));
        sb.AppendLine((DiagnosticLanguage.English ? $"Side: {(r.Face == BoardFace.Bottom ? "bottom (mirrored, viewed from copper)" : "top (not mirrored)")}" : $"Cara: {(r.Face == BoardFace.Bottom ? "inferior (espejo, vista desde el cobre)" : "superior (sin espejo)")}"));
        sb.AppendLine((DiagnosticLanguage.English ? $"Size on CNC: {r.WidthMm.ToString("0.00", Inv)} × {r.HeightMm.ToString("0.00", Inv)} mm" : $"Tamaño sobre la CNC: {r.WidthMm.ToString("0.00", Inv)} × {r.HeightMm.ToString("0.00", Inv)} mm") +
                      (DiagnosticLanguage.English ? $"{(r.Rotated ? " (rotated 90°)" : "")}; machine travel {o.TravelXMm.ToString("0", Inv)} × " : $"{(r.Rotated ? " (girada 90°)" : "")}; recorrido de la máquina {o.TravelXMm.ToString("0", Inv)} × ") +
                      (DiagnosticLanguage.English ? $"{o.TravelYMm.ToString("0", Inv)} mm: {(r.FitsMachine ? "fits" : "DOES NOT FIT")}" : $"{o.TravelYMm.ToString("0", Inv)} mm: {(r.FitsMachine ? "cabe" : "NO CABE")}"));
        sb.AppendLine((DiagnosticLanguage.English ? $"Preset: {p.DisplayName} (effective width {p.ToolMm.ToString("0.0##", Inv)} mm, depth {p.DepthMm.ToString("0.0##", Inv)} mm, " : $"Preset: {p.DisplayName} (ancho efectivo {p.ToolMm.ToString("0.0##", Inv)} mm, prof {p.DepthMm.ToString("0.0##", Inv)} mm, ") +
                      (DiagnosticLanguage.English ? $"{p.Passes} passes spaced {p.StepMm.ToString("0.0##", Inv)} mm, F{p.FeedMmMin}/{p.PlungeMmMin}, {p.SpindleRpm} rpm)" : $"{p.Passes} pasadas cada {p.StepMm.ToString("0.0##", Inv)} mm, F{p.FeedMmMin}/{p.PlungeMmMin}, {p.SpindleRpm} rpm)"));
        sb.AppendLine((DiagnosticLanguage.English ? $"Isolation: {r.Isolation.Count} loops, {r.IsolationLengthMm.ToString("0", Inv)} mm of cutting " : $"Aislamiento: {r.Isolation.Count} anillos, {r.IsolationLengthMm.ToString("0", Inv)} mm de corte ") +
                      $"(~{Math.Ceiling(r.IsolationLengthMm / Math.Max(1, p.FeedMmMin))} min)");
        sb.AppendLine((DiagnosticLanguage.English ? $"Holes: {r.DrillCount}; " : $"Barrenos: {r.DrillCount}; ") + string.Join(", ", r.DrillGroups.Select(g => (DiagnosticLanguage.English ? $"drill {g.Key.ToString("0.0#", Inv)} mm: {g.Value.Count}" : $"broca {g.Key.ToString("0.0#", Inv)} mm: {g.Value.Count}"))) +
                      (DiagnosticLanguage.English ? $"; to {(-(p.BoardThicknessMm + 0.2)).ToString("0.0#", Inv)} mm" : $"; a {(-(p.BoardThicknessMm + 0.2)).ToString("0.0#", Inv)} mm"));
        sb.AppendLine((DiagnosticLanguage.English ? $"Outline: {(r.Contour.Count > 0 ? $"{r.ContourDepths.Count} passes of {p.ContourStepMm.ToString("0.0#", Inv)} mm with a {p.ContourToolMm.ToString("0.0#", Inv)} mm cutter" : "none")}" : $"Contorno: {(r.Contour.Count > 0 ? $"{r.ContourDepths.Count} pasadas de {p.ContourStepMm.ToString("0.0#", Inv)} mm con fresa de {p.ContourToolMm.ToString("0.0#", Inv)}" : "no")}"));
        sb.AppendLine();
        sb.AppendLine(DiagnosticLanguage.Text("Hallazgos:", "Findings:"));
        foreach (var i in r.Info) sb.AppendLine("  - " + i);
        sb.AppendLine();
        sb.AppendLine(r.Warnings.Count == 0 ? DiagnosticLanguage.Text("Sin avisos.", "No warnings.") : DiagnosticLanguage.Text("AVISOS (revisar antes de fresar):", "WARNINGS (review before milling):"));
        foreach (var w in r.Warnings) sb.AppendLine("  ! " + w);
        sb.AppendLine();
        sb.AppendLine(DiagnosticLanguage.Text("Archivos, en orden de uso (mismo origen X0 Y0; entre uno y otro solo se cambia la herramienta y se vuelve a tocar Z0):", "Files, in order of use (same X0 Y0 origin; between files change only the tool and probe Z0 again):"));
        foreach (var (name, _) in r.Files) sb.AppendLine("  " + name);
        return sb.ToString();
    }
}
