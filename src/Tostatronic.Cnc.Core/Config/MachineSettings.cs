using System.Text.Json;
using System.Text.Json.Serialization;
using Tostatronic.Cnc.Core.Motion;

namespace Tostatronic.Cnc.Core.Config;

/// <summary>Tipo de máquina (protocolo) con el que habla la aplicación.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum MachineKind
{
    /// <summary>Wegstr: la PC genera los pasos y los manda en paquetes binarios (9600 baudios).</summary>
    Wegstr,
    /// <summary>CNC genérica con firmware GRBL 1.1 (3018 y similares): se le manda G-code (115200 baudios).</summary>
    Grbl,
}

/// <summary>
/// Ajustes de máquina equivalentes a los de Wegstr (ver docs/wegstr-analisis.md §6),
/// persistidos como JSON editable.
/// </summary>
public sealed class MachineSettings
{
    /// <summary>Máquina seleccionada en la ventana principal.</summary>
    public MachineKind MachineKind { get; set; } = MachineKind.Wegstr;

    // ---- solo GRBL ----

    /// <summary>Baudios del puerto serial de GRBL (115200 en GRBL 1.1; 9600 en placas muy viejas).</summary>
    public int GrblBaudRate { get; set; } = 115200;

    /// <summary>Avance del jog y de IR A POSICIÓN / IR A CERO en X e Y (mm/min, al 100 % de velocidad). GRBL lo recorta a su máximo ($110/$111).</summary>
    public double GrblJogFeedMmMin { get; set; } = 1000;

    /// <summary>Avance del jog en Z (mm/min, al 100 %).</summary>
    public double GrblJogFeedZMmMin { get; set; } = 300;

    /// <summary>Avance de bajada de la sonda al calibrar altura (mm/min). Más lento = más preciso.</summary>
    public double GrblProbeFeedMmMin { get; set; } = 60;

    /// <summary>Avance de corte si el G-code no trae F (mm/min).</summary>
    public double GrblDefaultFeedMmMin { get; set; } = 100;

    /// <summary>RPM (palabra S) para el husillo cuando el G-code o el botón no la indican. 0 = usar el máximo de GRBL ($30).</summary>
    public double GrblSpindleRpm { get; set; } = 0;

    /// <summary>Segundos de espera para que el husillo tome velocidad al reanudar tras un cambio de herramienta.</summary>
    public double GrblSpindleSpinUpS { get; set; } = 2.0;

    // ---- comunes ----

    /// <summary>Pasos por 10 mm por eje ("corrección ligera" de Wegstr, 2400–2600, default 2500 → 0.004 mm/paso).</summary>
    public int StepsPer10mmX { get; set; } = 2500;
    public int StepsPer10mmY { get; set; } = 2500;
    public int StepsPer10mmZ { get; set; } = 2500;

    /// <summary>Valor del paquete 0x7F (2 = PC rápida .. 20 = lenta).</summary>
    public int Performance { get; set; } = 4;

    public double GoZeroSafeHeightMm { get; set; } = 5.0;
    public bool GoZeroSafeHeightEnabled { get; set; } = false;

    /// <summary>Encender el husillo automáticamente al iniciar un trabajo.</summary>
    public bool AutoSpindle { get; set; } = false;

    /// <summary>Tamaño de celda de la rejilla del auto level, en mm (0.5–70, default 1.0).</summary>
    public double AutoLevelRasterMm { get; set; } = 1.0;

    /// <summary>Altura segura entre sondeos, en mm (0.1–40; con traslados ≥ 10 mm se usa mínimo 2.0).</summary>
    public double AutoLevelSafeZMm { get; set; } = 1.0;

    /// <summary>Compensación del juego (backlash) del husillo de Z al invertir el ajuste, en pasos (0–30, default 4 = 0.016 mm).</summary>
    public int AutoLevelZBacklashSteps { get; set; } = 4;

    /// <summary>
    /// Sentido del conteo de Z que reporta el firmware en el toque de sonda. Por defecto (false)
    /// se asume lo observado en la máquina real el 2026-10-21: el contador CRECE al bajar
    /// (docs/wegstr-analisis.md §4.2 y §10). Solo activar si en una placa inclinada las
    /// diferencias salieran con el signo al revés.
    /// </summary>
    public bool ProbeZReportInverted { get; set; } = false;

    /// <summary>Recorrido útil de la mesa en X y Y (mm). Decide si una placa cabe y si hay que girarla 90° al generar desde Gerber.</summary>
    public double TravelXMm { get; set; } = 100;
    public double TravelYMm { get; set; } = 140;

    public int StepsPer10mm(Axis axis) => axis switch
    {
        Axis.X => StepsPer10mmX,
        Axis.Y => StepsPer10mmY,
        _ => StepsPer10mmZ,
    };

    public double MmPerStep(Axis axis) => 10.0 / StepsPer10mm(axis);

    public long StepsFromMm(Axis axis, double mm) => (long)Math.Round(mm / MmPerStep(axis));

    public double MmFromSteps(Axis axis, long steps) => steps * MmPerStep(axis);

    // ---- persistencia ----

    [JsonIgnore]
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                     "TostatronicCnc", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public static MachineSettings Load(string? path = null)
    {
        path ??= DefaultPath;
        try
        {
            if (File.Exists(path))
                return JsonSerializer.Deserialize<MachineSettings>(File.ReadAllText(path), JsonOptions) ?? new MachineSettings();
        }
        catch (Exception)
        {
            // archivo corrupto: se regresa a los valores por defecto
        }
        return new MachineSettings();
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, JsonOptions));
    }
}
