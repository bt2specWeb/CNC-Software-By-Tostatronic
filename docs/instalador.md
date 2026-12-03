# Instalador y actualizaciones por internet

Tostatronic PCB CNC se reparte como un instalador (`TostatronicCNC-Setup.exe`) y **se actualiza solo**: al abrir, el programa consulta en internet cuál es la última versión publicada y, si es más nueva que la instalada, ofrece descargarla e instalarla.

## Para quien lo usa

1. En la página del repositorio, entra a **Releases** y descarga `TostatronicCNC-Setup.exe`.
2. Ábrelo. No pide permisos de administrador ni tener .NET instalado.
   Windows puede mostrar el aviso azul «Windows protegió su PC» porque el instalador no lleva firma digital de pago: pulsa **Más información → Ejecutar de todas formas**.
3. Al terminar se abre el programa. Queda en el menú Inicio (y en el escritorio, si lo marcaste), junto con una carpeta **Ejemplos** con archivos G-code y un ZIP de Gerber para probar.

Cuando haya una versión nueva, al abrir el programa aparece una ventana con tres opciones: **actualizar**, **Recuérdame más tarde** o **Saltar esta versión**. Al actualizar, el programa se cierra, se instala la versión nueva y vuelve a abrir. La configuración (puerto, máquina, presets) se conserva.

Sin internet el programa abre normal: buscar actualizaciones nunca lo bloquea. La búsqueda se hace solo al abrir, nunca a media calibración ni a medio trabajo.

## Cómo funciona

- Biblioteca: [AutoUpdater.NET](https://github.com/ravibpatel/AutoUpdater.NET) (`src/Tostatronic.Cnc.App/Updater.cs`).
- El programa lee `tostatronic-cnc.xml` del **último release** de GitHub (`releases/latest/download/…`). Ese XML dice la versión, de dónde bajar el instalador y su SHA-256, que se verifica antes de ejecutarlo.
- El instalador se hace con [Inno Setup 6](https://jrsoftware.org/isinfo.php) (`installer/TostatronicCNC.iss`): instala por usuario, es autocontenido (trae .NET dentro) y reemplaza a la versión anterior.
- Al correr desde el código en modo Debug no se buscan actualizaciones.

## Publicar una versión nueva

Requisitos (una sola vez): .NET SDK, Inno Setup 6 (`winget install JRSoftware.InnoSetup`) y `gh` con sesión iniciada.

1. Sube la versión en `src/Tostatronic.Cnc.App/Tostatronic.Cnc.App.csproj` (las tres líneas: `Version`, `AssemblyVersion`, `FileVersion`).
2. Haz commit y push de los cambios.
3. Genera y revisa el instalador:

   ```powershell
   .\installer\publicar.ps1
   ```

   Deja `artifacts\TostatronicCNC-Setup.exe` y `artifacts\tostatronic-cnc.xml` (la carpeta `artifacts` no se sube al repositorio).
4. Publícalo:

   ```powershell
   .\installer\publicar.ps1 -Publicar -Notas "Qué cambió en esta versión"
   ```

   Crea el release `vX.Y.Z` en GitHub con los dos archivos. Desde ese momento, quien abra el programa recibe el aviso.

**No cambies `AppId` en el `.iss`:** es lo que permite que la versión nueva reemplace a la anterior.

## Probar la actualización sin publicar

Con una compilación Debug, la variable de entorno `TOSTATRONIC_CNC_UPDATE_XML` apunta el programa a otro XML (por ejemplo uno servido en `http://127.0.0.1`) con una versión mayor. Así se probó el ciclo completo: aviso, descarga, instalación silenciosa y reapertura.
