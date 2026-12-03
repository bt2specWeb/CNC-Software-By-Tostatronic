using System.Text;
using Tostatronic.Cnc.Core.Config;
using Tostatronic.Cnc.Core.Machine;
using Tostatronic.Cnc.Core.Motion;
using Tostatronic.Cnc.Core.Protocol;

namespace Tostatronic.Cnc.Tests;

public class GrblTests
{
    /// <summary>Enlace serial de mentira para alimentar al GrblLink byte por byte.</summary>
    private sealed class FakeSerial : ISerialLink
    {
        public string Name => "fake";
        public bool IsOpen { get; private set; }
        public event Action<byte[]>? DataReceived;
        public List<byte[]> Written { get; } = new();
        public void Open() => IsOpen = true;
        public void Close() => IsOpen = false;
        public void Write(byte[] data) { lock (Written) Written.Add(data); }
        public void Feed(string text) => DataReceived?.Invoke(Encoding.ASCII.GetBytes(text));
        public void Dispose() { }
    }

    private static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 15000)
    {
        var start = Environment.TickCount64;
        while (!condition())
        {
            if (Environment.TickCount64 - start > timeoutMs)
                throw new TimeoutException("La condición no se cumplió a tiempo.");
            await Task.Delay(15);
        }
    }

    private static MachineSettings Settings() => new() { MachineKind = MachineKind.Grbl };

    private static async Task<GrblController> ConnectAsync(Action<SimulatedGrbl>? configure = null, MachineSettings? settings = null)
    {
        var c = new GrblController(settings ?? Settings()) { SimulationMode = true };
        Assert.True(await c.ConnectAsync());
        configure?.Invoke(c.Simulator!);
        return c;
    }

    /// <summary>Conecta con el simulador en modo instantáneo (los movimientos no tardan).</summary>
    private static async Task<GrblController> ConnectInstantAsync()
    {
        var c = await ConnectAsync(s => s.Instant = true);
        return c;
    }

    private static string TempProgram(string text)
    {
        string path = Path.Combine(Path.GetTempPath(), "grbl_test_" + Guid.NewGuid().ToString("N") + ".nc");
        File.WriteAllText(path, text);
        return path;
    }

    // ---- protocolo ----

    [Fact]
    public void ElReporteDeEstadoSeParteAunqueLlegueEnPedazos()
    {
        var serial = new FakeSerial();
        using var link = new GrblLink(serial);
        var got = new List<GrblStatus>();
        link.StatusReceived += got.Add;

        serial.Feed("<Idle|MPos:10.000,20.0");
        serial.Feed("00,-3.500|FS:0,0|WCO:1.000,2.000,-5.000|Ov:90,50,100>\r\n");
        serial.Feed("<Hold:0|MPos:11.000,20.000,-3.500|FS:0,0|Pn:P>\r\n");
        serial.Feed("<Run|WPos:1.000,2.000,3.000|FS:100,0>\r\n");

        Assert.Equal(3, got.Count);
        Assert.Equal(GrblState.Idle, got[0].State);
        Assert.Equal(9.0, got[0].Wx, 6);
        Assert.Equal(18.0, got[0].Wy, 6);
        Assert.Equal(1.5, got[0].Wz, 6);
        Assert.Equal(90, got[0].FeedOverride);
        Assert.Equal(50, got[0].RapidOverride);
        // el WCO se recuerda entre reportes; Hold trae su subestado y el pin de la sonda
        Assert.Equal(GrblState.Hold, got[1].State);
        Assert.Equal(0, got[1].SubState);
        Assert.True(got[1].ProbePin);
        Assert.Equal(10.0, got[1].Wx, 6);
        Assert.Null(got[1].FeedOverride);
        // con $10 en WPos se reconstruye la posición de máquina
        Assert.Equal(GrblState.Run, got[2].State);
        Assert.Equal(2.0, got[2].Mx, 6);
        Assert.Equal(-2.0, got[2].Mz, 6);
    }

    [Fact]
    public async Task UnaLineaEsperaSuOkYLosErroresYAlarmasSeReportan()
    {
        var serial = new FakeSerial();
        using var link = new GrblLink(serial) { TimeoutMs = 3000 };

        var t1 = link.SendLineAsync("G0 X1");
        await Task.Delay(30);
        Assert.False(t1.IsCompleted);
        serial.Feed("ok\r\n");
        await t1;

        var t2 = link.SendLineAsync("G5");
        await Task.Delay(30);
        serial.Feed("error:20\r\n");
        var err = await Assert.ThrowsAsync<GrblErrorException>(() => t2);
        Assert.Equal(20, err.Code);

        var t3 = link.SendLineAsync("G38.2 Z-5 F50");
        await Task.Delay(30);
        serial.Feed("ALARM:5\r\n");
        var alarm = await Assert.ThrowsAsync<GrblAlarmException>(() => t3);
        Assert.Equal(5, alarm.Code);

        link.LastProbe = null;
        serial.Feed("[PRB:1.000,2.000,-4.321:1]\r\n");
        Assert.NotNull(link.LastProbe);
        Assert.True(link.LastProbe!.Value.Success);
        Assert.Equal(-4.321, link.LastProbe.Value.Z, 6);
    }

    [Fact]
    public async Task SinDatosDeLaMaquinaLaLineaTerminaEnTimeout()
    {
        var serial = new FakeSerial();
        using var link = new GrblLink(serial) { TimeoutMs = 300 };
        await Assert.ThrowsAsync<MachineTimeoutException>(() => link.SendLineAsync("G0 X1"));
    }

    [Fact]
    public async Task ElSaludoDetectaUnGrblYSuAusencia()
    {
        var serial = new FakeSerial();
        using var link = new GrblLink(serial);
        var hs = link.HandshakeAsync(1000);
        await Task.Delay(30);
        serial.Feed("\r\nGrbl 1.1h ['$' for help]\r\n");
        Assert.StartsWith("Grbl 1.1h", await hs);

        var silent = new FakeSerial();
        using var link2 = new GrblLink(silent);
        Assert.Null(await link2.HandshakeAsync(150));
    }

    // ---- controlador ----

    [Fact]
    public async Task ConectaYLeeLaVersionYLosAjustes()
    {
        using var c = await ConnectInstantAsync();
        Assert.Equal(MachineStatus.Inactivo, c.Status);
        Assert.StartsWith("Grbl 1.1", c.FirmwareVersion);
        Assert.Equal(1000, c.DefaultSpindleRpm); // $30 del simulador
        Assert.Equal(MachineKind.Grbl, c.Kind);
    }

    [Fact]
    public async Task LaFabricaCreaElControladorSegunElAjuste()
    {
        using var grbl = MachineFactory.Create(new MachineSettings { MachineKind = MachineKind.Grbl });
        using var wegstr = MachineFactory.Create(new MachineSettings { MachineKind = MachineKind.Wegstr });
        Assert.IsType<GrblController>(grbl);
        Assert.IsType<MachineController>(wegstr);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task ArrancaEnAlarmaYSeDesbloquea()
    {
        var c = new GrblController(Settings()) { SimulationMode = true };
        using var _ = c;
        // el simulador se crea al conectar: se reconecta ya con el bloqueo activado
        Assert.True(await c.ConnectAsync());
        c.Simulator!.StartLocked = true;
        c.Simulator.Write(new byte[] { 0x18 }); // reinicio: ahora sí arranca bloqueado
        await WaitForAsync(() => c.Status == MachineStatus.Alarma);

        var warnings = new List<string>();
        c.Warning += warnings.Add;
        await c.JogStepAsync(Axis.X, +1, 1);       // bloqueado: no se mueve
        Assert.Equal(0, c.Simulator.MachineX, 6);
        Assert.Contains(warnings, w => w.Contains("DESBLOQUEAR"));

        await c.UnlockAsync();
        Assert.Equal(MachineStatus.Inactivo, c.Status);
        await c.JogStepAsync(Axis.X, +1, 1);
        Assert.Equal(1.0, c.Simulator.MachineX, 3);
    }

    [Fact]
    public async Task JogPorPasosCerosIrAPosicionEIrACero()
    {
        using var c = await ConnectInstantAsync();
        var sim = c.Simulator!;

        await c.JogStepAsync(Axis.X, +1, 10);
        await c.JogStepAsync(Axis.Y, -1, 1);
        await c.JogStepAsync(Axis.Z, -1, 0.1);
        Assert.Equal(10.0, sim.MachineX, 3);
        Assert.Equal(-1.0, sim.MachineY, 3);
        Assert.Equal(-0.1, sim.MachineZ, 3);

        c.ZeroAll();
        await WaitForAsync(() => Math.Abs(sim.WorkX) < 1e-6 && Math.Abs(sim.WorkZ) < 1e-6 && Math.Abs(c.Xmm) < 1e-6);
        Assert.Equal(10.0, sim.MachineX, 3); // fijar el cero no mueve la máquina

        await c.MoveToAsync(5, 7, 2, relative: false);
        Assert.Equal(5.0, c.Xmm, 3);
        Assert.Equal(7.0, c.Ymm, 3);
        Assert.Equal(2.0, c.Zmm, 3);

        await c.MoveToAsync(-1.5, null, null, relative: true);
        Assert.Equal(3.5, c.Xmm, 3);
        Assert.Equal(7.0, c.Ymm, 3);

        c.ZeroAxis(Axis.Y);
        await WaitForAsync(() => Math.Abs(c.Ymm) < 1e-6);
        Assert.Equal(3.5, c.Xmm, 3);

        await c.GoToZeroAsync();
        Assert.Equal(0.0, c.Xmm, 3);
        Assert.Equal(0.0, c.Ymm, 3);
        Assert.Equal(0.0, c.Zmm, 3);
        Assert.Equal(MachineStatus.Inactivo, c.Status);
    }

    [Fact]
    public async Task JogContinuoAvanzaMientrasSeMantieneYSeDetieneAlSoltar()
    {
        using var c = await ConnectAsync(s => s.SpeedFactor = 1);
        var sim = c.Simulator!;
        c.StartJog(Axis.X, +1);
        await WaitForAsync(() => sim.MachineX > 2.0);
        Assert.Equal(MachineStatus.Jog, c.Status);
        c.StopJog(Axis.X);
        await WaitForAsync(() => c.Status == MachineStatus.Inactivo);
        double stopped = sim.MachineX;
        await Task.Delay(250);
        Assert.Equal(stopped, sim.MachineX, 6); // el jog se canceló: ya no queda nada en cola
        Assert.Equal(0.0, sim.MachineY, 6);
        Assert.Contains(sim.ReceivedLines, l => l.StartsWith("$J=G91G21X"));
    }

    [Fact]
    public async Task HusilloManualUsaElMaximoDeGrbl()
    {
        using var c = await ConnectInstantAsync();
        await c.SetSpindleAsync(true);
        Assert.True(c.SpindleOn);
        Assert.True(c.Simulator!.SpindleOn);
        Assert.Equal(1000, c.Simulator.SpindleRpm);
        await c.SetSpindleAsync(false);
        Assert.False(c.Simulator.SpindleOn);
    }

    [Fact]
    public async Task LaBarraDeVelocidadAjustaElPorcentajeDeAvance()
    {
        using var c = await ConnectInstantAsync();
        c.SpeedPercent = 63;
        await WaitForAsync(() => c.Simulator!.FeedOverride == 63);
        c.SpeedPercent = 100;
        await WaitForAsync(() => c.Simulator!.FeedOverride == 100);
        await Task.Delay(700); // los reportes posteriores no deben descuadrarlo
        Assert.Equal(100, c.Simulator!.FeedOverride);
    }

    // ---- trabajos ----

    private const string SmallJob = """
        ( prueba )
        G21 G90 G17 G94
        G0 Z2.000
        M3 S10000
        G0 X1.000 Y1.000
        G1 Z-0.100 F60
        G1 X11.000 Y1.000 F150
        G1 X11.000 Y6.000
        G2 X9.000 Y8.000 I-2.000 J0
        G1 X1.000 Y1.000
        G0 Z2.000
        G81 X20.000 Y5.000 Z-1.700 R0.500 F30
        M5
        G0 X0 Y0
        M2
        """;

    [Fact]
    public async Task UnTrabajoSeMandaLineaPorLineaYTermina()
    {
        using var c = await ConnectInstantAsync();
        var sim = c.Simulator!;
        string path = TempProgram(SmallJob);
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado);

            Assert.True(c.Job!.IsFinished);
            Assert.Equal(100.0, c.Job.ProgressPercent, 3);
            Assert.False(sim.SpindleOn);
            Assert.Equal(0.0, sim.WorkX, 3);
            Assert.Equal(0.0, sim.WorkY, 3);
            Assert.Equal(2.0, sim.WorkZ, 3);

            var lines = sim.ReceivedLines;
            Assert.Contains("M3S10000", lines);
            Assert.Contains("G1Z-0.100F60", lines);
            Assert.Contains("G1X11.000Y1.000F150", lines);
            Assert.Contains("G1X11.000Y6.000", lines);              // el avance no se repite
            Assert.Contains("G2X9.000Y8.000I-2.000J0.000", lines);  // sin calibración el arco va nativo
            // el ciclo de taladrado G81 se manda expandido (GRBL no tiene ciclos)
            Assert.Contains("G0X20.000Y5.000", lines);
            Assert.Contains("G0Z0.500", lines);
            Assert.Contains("G1Z-1.700F30", lines);
            Assert.DoesNotContain(lines, l => l.StartsWith("G81"));
            // el corte más profundo fue el barreno
            Assert.Equal(-1.7, sim.CutTrace.Min(p => p.Z), 3);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task M3SinSUsaLasRpmPorDefecto()
    {
        using var c = await ConnectInstantAsync();
        string path = TempProgram("G0 Z1\nM3\nG1 X2 F100\nM5\nM2\n");
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado);
            Assert.Contains("M3S1000", c.Simulator!.ReceivedLines);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task UnEjemploRealCorreCompleto()
    {
        using var c = await ConnectInstantAsync();
        c.LoadProgram(Fixtures.Example("LM555_v2_1_aislamiento.nc"));
        c.StartOrResumeJob();
        await WaitForAsync(() => c.Status is MachineStatus.Terminado or MachineStatus.Detenido or MachineStatus.Alarma, 60000);
        Assert.Equal(MachineStatus.Terminado, c.Status);
        Assert.Equal(0.0, c.Simulator!.WorkX, 3);
        Assert.Equal(0.0, c.Simulator.WorkY, 3);
        Assert.False(c.Simulator.SpindleOn);
    }

    private const string LongJob = """
        G0 Z1
        M3 S1000
        G1 Z-0.1 F300
        G1 X40 F300
        G1 Y40
        G1 X0
        G1 Y0
        G0 Z1
        M5
        M2
        """;

    [Fact]
    public async Task PausaYReanudaConFeedHold()
    {
        using var c = await ConnectAsync(s => s.SpeedFactor = 40);
        var sim = c.Simulator!;
        string path = TempProgram(LongJob);
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => sim.WorkX > 3);
            c.PauseJob();
            Assert.Equal(MachineStatus.Pausado, c.Status);
            await Task.Delay(120);
            double x = sim.WorkX, y = sim.WorkY;
            await Task.Delay(250);
            Assert.Equal(x, sim.WorkX, 6);  // quieta mientras dura la pausa
            Assert.Equal(y, sim.WorkY, 6);
            Assert.True(sim.SpindleOn);      // la pausa no apaga el husillo

            // en pausa GRBL no acepta movimientos manuales
            await c.JogStepAsync(Axis.Z, +1, 5);
            Assert.Equal(MachineStatus.Pausado, c.Status);

            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado, 30000);
            Assert.Equal(0.0, sim.WorkX, 3);
            Assert.Equal(0.0, sim.WorkY, 3);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ParadaDetieneVaciaLaColaYApagaElHusillo()
    {
        using var c = await ConnectAsync(s => s.SpeedFactor = 20);
        var sim = c.Simulator!;
        string path = TempProgram(LongJob);
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => sim.WorkX > 3);
            c.StopJob();
            await WaitForAsync(() => c.Status == MachineStatus.Detenido);
            await Task.Delay(150);
            double x = sim.WorkX, y = sim.WorkY;
            await Task.Delay(300);
            Assert.Equal(x, sim.WorkX, 6);
            Assert.Equal(y, sim.WorkY, 6);
            Assert.False(sim.SpindleOn);
            Assert.True(x < 40 || y < 40);   // no terminó el recorrido
            Assert.True(c.Job!.IsDead);

            // INICIO lo empieza desde el principio
            sim.SpeedFactor = 2000;
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado, 30000);
            Assert.Equal(0.0, sim.WorkX, 3);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task ParoDeEmergenciaDetieneTodo()
    {
        using var c = await ConnectAsync(s => s.SpeedFactor = 20);
        var sim = c.Simulator!;
        string path = TempProgram(LongJob);
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => sim.WorkX > 3);
            c.EmergencyStop();
            await WaitForAsync(() => c.Status == MachineStatus.Detenido);
            await Task.Delay(200);
            double x = sim.WorkX;
            await Task.Delay(300);
            Assert.Equal(x, sim.WorkX, 6);
            Assert.False(sim.SpindleOn);
            Assert.False(c.SpindleOn);

            // tras el paro la máquina sigue utilizable
            await c.JogStepAsync(Axis.Z, +1, 1);
            Assert.Equal(MachineStatus.Detenido, c.Status);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task CambioDeHerramientaPermiteMoverYRegresa()
    {
        using var c = await ConnectInstantAsync();
        var sim = c.Simulator!;
        string path = TempProgram("""
            G0 Z2
            M3 S1000
            G1 X5 Y5 F200
            G0 Z10
            M6
            M0
            G0 Z2
            G1 X10 Y5 F200
            M5
            M2
            """);
        try
        {
            c.LoadProgram(path);
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.EsperandoHerramienta);
            Assert.False(sim.SpindleOn);           // el husillo se apaga para cambiar la herramienta
            Assert.Equal(5.0, sim.WorkX, 3);
            Assert.Equal(10.0, sim.WorkZ, 3);

            await c.JogStepAsync(Axis.X, +1, 10);  // el usuario mueve la máquina
            await c.JogStepAsync(Axis.Z, -1, 1);
            Assert.Equal(15.0, sim.WorkX, 3);
            Assert.Equal(MachineStatus.EsperandoHerramienta, c.Status);

            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado);
            Assert.Equal(10.0, sim.WorkX, 3);
            Assert.Equal(5.0, sim.WorkY, 3);
            Assert.Equal(2.0, sim.WorkZ, 3);
            // regresó a X5 antes de seguir, y volvió a encender el husillo
            var lines = sim.ReceivedLines;
            int back = lines.IndexOf("G0X5.000Y5.000");
            Assert.True(back > 0);
            Assert.True(lines.LastIndexOf("M3S1000") > back);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task SiGrblDejaDeResponderElTrabajoSeDetiene()
    {
        using var c = await ConnectInstantAsync();
        var warnings = new List<string>();
        c.Warning += warnings.Add;
        string path = TempProgram("G0 Z1\nG1 X5 F100\nG4 P1\nG1 X10\nM2\n");
        try
        {
            c.LoadProgram(path);
            c.Simulator!.Instant = false;
            c.Simulator.SpeedFactor = 5;
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Simulator.WorkX > 0.5);
            c.Simulator.Silent = true; // la máquina deja de contestar
            await WaitForAsync(() => c.Status == MachineStatus.Detenido, 20000);
            Assert.Contains(warnings, w => w.Contains("dejó de responder"));
            Assert.True(c.Job!.IsDead);
        }
        finally { File.Delete(path); }
    }

    // ---- calibración de altura ----

    private const string LevelJob = """
        G0 Z2
        M3 S1000
        G0 X2 Y2
        G1 Z-0.1 F60
        G1 X22 Y2 F150
        G1 X22 Y14
        G1 X2 Y14
        G1 X2 Y2
        G0 Z2
        M5
        G0 X0 Y0
        M2
        """;

    [Fact]
    public async Task LaCalibracionMideLaInclinacionYElTrabajoLaSigue()
    {
        var settings = Settings();
        settings.AutoLevelRasterMm = 4;
        using var c = await ConnectAsync(s => s.Instant = true, settings);
        var sim = c.Simulator!;
        // placa inclinada, 3 mm abajo del punto de arranque
        sim.SurfaceZMm = (x, y) => -3.0 + 0.010 * x - 0.006 * y;
        string path = TempProgram(LevelJob);
        try
        {
            c.LoadProgram(path);
            int progress = 0;
            c.LevelingProgress += (_, _, _) => progress++;
            await c.AutoLevelAsync();

            Assert.NotNull(c.Leveling);
            Assert.True(c.ApplyLeveling);
            Assert.Equal(c.Leveling!.ProbePoints.Count, c.Leveling.OffsetCount);
            Assert.Equal(progress, c.Leveling.OffsetCount);
            Assert.Equal(MachineStatus.Inactivo, c.Status);
            // Z0 quedó en el contacto de X0 Y0 y la máquina termina 2 mm arriba, en el origen
            Assert.Equal(0.0, sim.WorkX, 3);
            Assert.Equal(0.0, sim.WorkY, 3);
            Assert.Equal(2.0, sim.WorkZ, 3);
            Assert.Equal(-1.0, sim.MachineZ, 3);

            // cada punto medido coincide con el plano (resolución del mapa: 0.004 mm)
            var s = c.Settings;
            foreach (var p in c.Leveling.ProbePoints)
            {
                Assert.True(c.Leveling.TryGetOffset(p.Cell, out int steps));
                double x = s.MmFromSteps(Axis.X, p.XSteps), y = s.MmFromSteps(Axis.Y, p.YSteps);
                Assert.Equal(0.010 * x - 0.006 * y, steps * s.MmPerStep(Axis.Z), 2);
            }
            Assert.True(File.Exists(path + ".nivel.json"));

            // el trabajo corta a profundidad constante respecto a la placa inclinada
            sim.CutTrace.Clear();
            c.StartOrResumeJob();
            await WaitForAsync(() => c.Status == MachineStatus.Terminado, 30000);
            var cuts = sim.CutTrace.Where(p => p.Z < 0.5 && p.X > 1.9 && p.Y > 1.9).ToList();
            Assert.True(cuts.Count > 40);     // los cortes se partieron en tramos cortos
            foreach (var p in cuts.Where(p => p.Z < 0.3))
            {
                double surface = 0.010 * p.X - 0.006 * p.Y;
                // entre puntos medidos (cada 4 mm) la altura se interpola: unas centésimas de margen
                Assert.InRange(p.Z - surface, -0.1 - 0.03, -0.1 + 0.03);
            }
            // y de verdad hubo compensación: la Z de corte no fue constante
            var zs = cuts.Where(p => p.Z < 0.3).Select(p => p.Z).ToList();
            Assert.True(zs.Max() - zs.Min() > 0.15);
        }
        finally
        {
            File.Delete(path);
            File.Delete(path + ".nivel.json");
        }
    }

    [Fact]
    public async Task SinContactoLaCalibracionSeCancelaSinAlarma()
    {
        using var c = await ConnectInstantAsync();
        c.Simulator!.SurfaceZMm = null; // la sonda nunca toca
        var warnings = new List<string>();
        c.Warning += warnings.Add;
        string path = TempProgram(LevelJob);
        try
        {
            c.LoadProgram(path);
            await c.AutoLevelAsync();
            Assert.Null(c.Leveling);
            Assert.False(c.ApplyLeveling);
            Assert.Contains(warnings, w => w.Contains("no detectó la placa"));
            Assert.Equal(MachineStatus.Inactivo, c.Status); // G38.3 no deja a GRBL en alarma
            // y GRBL quedó en coordenadas absolutas
            await c.MoveToAsync(1, 1, null, relative: false);
            Assert.Equal(1.0, c.Xmm, 3);
        }
        finally { File.Delete(path); }
    }
}
