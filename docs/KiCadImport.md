# Direct KiCad PCB import

Requirements: KiCad 8 or later (including its command-line utility, kicad-cli),
and the .NET 8 Windows desktop application. Tested CLI export syntax with KiCad
10.0.8. Use the CLI version compatible with the board file.

1. In KiCad PCB Editor, refill copper zones if applicable, run DRC, and save the
   board. Unsaved editor changes are not imported.
2. In Tostatronic CNC, open **PCB CAM**, then **Open KiCad PCB**; select the
   saved .kicad_pcb file. The app discovers KiCad on PATH or under Program Files.
   If necessary, select kicad-cli.exe manually; KICAD_CLI can also specify its path.
3. KiCad exports the front and back copper, Edge.Cuts, and metric Excellon drill
   data automatically from a temporary snapshot, using a common absolute origin.
   The source design is not changed. A closed Edge.Cuts outline is required.
4. Inspect board dimensions, copper, drills, contour, warnings and side selection.
   Select appropriate tooling and machine travel. Bottom copper is mirrored by
   the existing CAM engine, not by KiCad. Use the existing two-sided wizard for
   registered two-sided jobs.
5. Save the generated files to a dedicated output directory, then select a file
   and load it into the main CNC window. Use simulation with the physical
   controller disconnected. Inspect the code, toolpath, and warnings before
   considering a real job. This integration does not change the existing CAM
   engine, slot approximation, cutter settings, or height compensation.

## Tests

Normal test suite (CLI-dependent test skipped):

    dotnet test tests/Tostatronic.Cnc.Tests -c Release

Opt into the real integration test on Windows PowerShell:

    $env:TOSTATONIC_KICAD_E2E = '1'
    dotnet test tests/Tostatronic.Cnc.Tests -c Release

It exports the bundled 20 x 10 mm two-layer PCB with KiCad, verifies matching
copper/drill coordinates and outline, generates both sides' isolation, drill and
contour output, parses each G-code program, and verifies temporary-file cleanup.
This is a software test and does not drive real hardware.
