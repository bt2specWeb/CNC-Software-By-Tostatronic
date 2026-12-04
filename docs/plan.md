# Plan: Tostatronic PCB CNC

Programa de escritorio Windows que reemplaza al software Wegstr: controla la CNC directamente
(protocolo binario documentado en `wegstr-analisis.md`) y genera las trayectorias de PCB desde
Gerber/Excellon de EasyEDA o ejecuta G-code ya hecho, con calibración de altura estilo Wegstr,
una o dos caras. Interfaz en español.

## 1. Stack

- **C# .NET 8, WPF**, MVVM con **CommunityToolkit.Mvvm**.
- **System.IO.Ports** para el serial (9600 8N1 es trivial; sin dependencias nativas).
- **Clipper2** (`Clipper2` en NuGet) para uniones y desplazamientos de polígonos (aislamiento).
  Es la misma matemática que usa Shapely en tus scripts (offset + unión), determinista y rápida.
- **Parser Gerber RS-274X y Excellon propios** (subconjunto que emite EasyEDA Std). No hay
  librería .NET madura y mantenida para Gerber; el dialecto de EasyEDA es acotado (apertures
  C/R/O/P, D01/D02/D03, G01/G02/G03, FS LA, MO MM/IN, LP, y poco más) y tenerlo propio nos deja
  controlar los avisos. Excellon es sencillo (T/X/Y, INCH/METRIC).
- Vista previa 2D con **DrawingVisual/StreamGeometry de WPF** (sin librería de gráficos; zoom y
  pan propios). Es suficiente y evita dependencias.
- **xUnit** para pruebas. JSON (`System.Text.Json`) para presets y sesiones.

## 2. Estructura de la solución

```
Tostatronic.Cnc.sln
├── src/Tostatronic.Cnc.Core          (sin UI, sin WPF)
│   ├── Protocol/      codificador de paquetes, enlace serial, flow control, ISerialLink,
│   │                  SimulatedMachine (firmware falso con superficie sintética y sonda)
│   ├── Motion/        planeador: G-code → pasos (Bresenham 3D, rampas, arcos, F clamp),
│   │                  contadores de posición, jog, GO ZERO
│   ├── GCode/         parser modal + expansión de ciclos + streaming con pausa/paro/progreso
│   ├── AutoLevel/     rejilla sobre trayectorias, secuencia de sondeo, mapa de alturas,
│   │                  aplicación (±1 paso + backlash), persistencia por placa y por cara
│   └── TwoSided/      transformación rígida (giro+desplazamiento, mínimos cuadrados),
│   │                  asistente de 4 puntos, predicción del siguiente punto
├── src/Tostatronic.Cnc.Cam           (sin UI)
│   ├── Gerber/        parser RS-274X; Excellon/   parser de barrenos; Zip/  carga del ZIP EasyEDA
│   ├── Isolation/     unión de cobre (Clipper2), pasadas de aislamiento, chequeo de separación
│   │                  mínima vs ancho efectivo, repaso por rectángulo
│   └── Jobs/          barrenos (agrupado por broca o broca única), contorno, espejo cara
│                      inferior, emisión de G-code (dialecto GRBL-compatible como tus .nc)
├── src/Tostatronic.Cnc.App           (WPF, español)
└── tests/Tostatronic.Cnc.Tests
    └── fixtures/      G-code de pcb_cnc.py/bascula_cnc.py y Gerbers de EasyEDA reales
```

Decisión clave: **el G-code es el formato intermedio universal**. Todo (generado o cargado)
pasa por el mismo pipeline: `G-code → planeador de pasos → auto level → paquetes serial`.
Así el repaso, las dos caras y el G-code externo reciben exactamente el mismo tratamiento.

## 3. Fases (cada una termina en algo que puedes probar con la máquina)

### Fase A — Conexión, jog y envío de G-code
- Protocolo completo (paquetes, ACK, timeout, detección de puerto, `0x7F`).
- **Modo simulación** desde el día 1: `SimulatedMachine` implementa `ISerialLink` con la cadencia
  y respuestas del firmware (incl. toque de sonda contra una superficie sintética inclinada).
  Toda la UI funciona sin máquina.
- UI: conexión/búsqueda, consola de diagnóstico, jog continuo + **jog por pasos (0.01/0.1/1/10)**,
  fijar ceros, GO ZERO, husillo, velocidad %, **paro de emergencia siempre visible** (deja de
  mandar y descarta cola), carga de .nc/.gcode, envío con barra de progreso, pausa/reanudar
  (con retorno a posición pausada), M0/M6 guiados.
- Prueba contigo: mover la máquina, Z0 por toque, correr un .nc de tus scripts.

### Fase B — Calibración de altura ✅ (implementada 2026-10-20; contrastada el 2026-10-21 con la captura del software original, ver `wegstr-analisis.md` §10; probada en la Wegstr el 2026-12-02)

Correcciones derivadas de la captura (2026-10-21): toda la calibración va con `0x3F` (el
contador del firmware solo es coherente así), el firmware cuenta Z positivo hacia abajo
(`diff = r0 − ri`), la subida entre puntos es relativa a la superficie local, la compensación
se aplica también en los G00 en XY, y la calibración queda en pausa reanudable (botón
"CONTINUAR CALIBRACIÓN", vuelve a referenciar en X0 Y0) si la máquina deja de contestar.
- Rejilla sobre trayectorias (raster configurable, default 1.0 mm), sondeo en el orden del
  recorrido con referencia en X0 Y0 (el contacto redefine Z0), mapa de alturas, aplicación con
  rampa de ±1 paso + desnivel completo en plunges + backlash de Z configurable.
- Guardar/cargar el mapa junto al G-code (`archivo.nc.nivel.json`); al recargar se ofrece pero
  no se aplica solo (solo vale con los mismos ceros).
- Ajuste `ProbeZReportInverted` para el signo del conteo Z del firmware (incertidumbre §8 del
  análisis): si en una placa inclinada las diffs salen al revés, se activa.
- Pendiente (se movió a Fase C, donde nace la vista previa 2D): vista del mapa medido en colores.
- Prueba contigo: placa real con auto level, comparar contra el resultado de Wegstr y verificar
  el signo de Z.

### Fase C — Gerber/Excellon → trayectorias de una cara ✅ (implementada 2026-10-20; falta validar con un ZIP real de EasyEDA)
- Entrada: **el ZIP de fabricación estándar** (Gerber RS-274X + Excellon) que EasyEDA exporta
  con un clic — ya no hace falta el truco de la consola F12 de `pcb_cnc.py`. Parser propio de
  Gerber (FS/MO, aperturas C/R/O/P y macros AM con variables y aritmética, trazos, arcos G75,
  regiones G36/G37, polaridad LPD/LPC) y de Excellon; capas detectadas por nombre
  (.GBL/.GTL/.GKO/.DRL); contorno encadenado de los trazos de la capa de contorno.
- Aislamiento sobre la **unión de todo el cobre** (Clipper2), N pasadas separadas `step`
  (offsets redondos + simplificación 0.01 mm, como los buffers de shapely del script),
  ordenamiento por cercanía (mejora: cada anillo arranca en su vértice más cercano), **aviso
  cuando dos redes están más cerca que el ancho efectivo** (el aislamiento no las separaría).
- Barrenos agrupados 0.8/1.0/1.2 como el script, o broca única configurable; contorno por
  fuera con pasadas de 0.3 mm, sin pestañas.
- Origen X0 Y0 esquina inferior izquierda **vista desde el cobre** (cara inferior en espejo X),
  Z0 en el cobre. Vista previa 2D (cobre, pasadas al ancho real de la herramienta, barrenos,
  contorno, origen). G-code con el mismo formato/encabezados de `pcb_cnc.py`.
- Presets editables (JSON en %APPDATA%): "V-bit 0.3 (efectivo 0.2) — probado" default, 0.3 y
  0.1 seleccionables, con todos los parámetros de la tabla.
- Ventana "PCB desde Gerber" en la app: cargar ZIP/carpeta, elegir cara, editar preset,
  vista previa, guardar los .nc y cargar el elegido directo a la máquina.
- Fixture de demostración en `examples gerber/Gerber_Demo_DIP8.zip` (DIP-8 con pistas).
- Validado (2026-10-20) contra una exportación real de EasyEDA Std v6.5.22 (placa pública de
  GitHub): formato 4.5, regiones G36/G37, polaridad LPC, contorno con muesca, dos Excellon
  (PTH y vías) en `METRIC,LZ,000.000`. Quirks corregidos: los pads ovalados vienen como slots
  G85 de 0.006 mm (ahora un solo barreno en el centro) y la semántica LZ/TZ estaba invertida
  (solo afectaba a Excellon de otros CAD con ceros suprimidos). La prueba
  `CargaUnZipConLaEstructuraDeEasyEdaStd` reproduce esa estructura con geometría propia.
- Validado (2026-11-04) con una exportación real de **Altium Designer**:
  pulgadas con `FSTAX23Y23` (ceros FINALES omitidos), `G54Dnn`, D01/D03 modales sin repetir el
  código, taladro como Gerber (`PTH_Drill.gbr`, cada flash es un barreno), archivos `Pads_*`,
  `Legend_*`, `.apr/.REP/.RUL/.EXTREP` que hay que ignorar. Novedades a raíz de eso: cargador
  con clasificación por nombre (EasyEDA, Altium, KiCad), **validaciones** (una/dos capas y cara
  preferida, cobre suelto lejos de la placa descartado con aviso, puentes entre redes ubicados
  en la vista previa, barrenos fuera del cobre, anillos delgados, contorno faltante → rectángulo
  del cobre más margen configurable), **giro de 90°** automático/forzado/nunca contra el
  recorrido de la máquina (`MachineSettings.TravelXMm/TravelYMm`, 100 × 140 por defecto),
  reporte de validación junto a los .nc y **línea de comandos** (`Tostatronic.Cnc.Cli`). La
  conversión se contrastó anillo por anillo contra una conversión independiente con shapely
  (Hausdorff máximo 0.02 mm, barrenos a 0.001 mm; shapely deja 6 anillos degenerados de
  0.008 mm de ancho dentro de letras que Clipper colapsa, correctamente).
- Probado en la Wegstr (2026-12-04). Pendiente: el cambio de herramienta guiado entre trabajos (hoy son
  archivos separados, como el script); zoom/pan en la vista previa; mapa de alturas en colores.

### Fase D — Dos caras con barrenos de calibración ✅ (implementada 2026-12-04; probada en la Wegstr el 2026-12-04; con GRBL solo en simulador)

Cómo quedó (botón "Placa de DOS CARAS: asistente paso a paso" en *PCB desde Gerber*):
- `Core/TwoSided`: `RigidTransform` (giro + desplazamiento por mínimos cuadrados, la misma fórmula de
  `bascula_cnc.py`) y `TwoSidedCalibration` (captura punto por punto, predicción del siguiente, error por
  punto, distancias medidas contra diseño, límite 0.10 mm).
- `Cam/Jobs/TwoSidedJob`: barrenos de calibración AGREGADOS por el programa (decisión de Jorge,
  2026-12-04; no son del diseño): `PlaceHoles` pone uno por esquina en un lugar libre de cobre en las dos
  caras, y con clic se quitan o se ponen en otro punto; broca configurable (1.0 mm por defecto); viajan en
  `CamOptions.ExtraDrills`. Numerados vistos en la cara 1 (1 junto a X0 Y0 y en sentido
  horario). Cara 1 = aislamiento + todos los barrenos; cara 2 = aislamiento + contorno. La cara 2 se genera
  con la corrección aplicada a la geometría (`CamOptions.SecondSide` / `Alignment`), no reescribiendo el
  G-code, así el regreso a X0 Y0 no se mueve. Con la placa girada 90° la segunda cara lleva media vuelta
  extra para que el volteo siga siendo de izquierda a derecha.
- `App/DosCaras*`: asistente de 5 pasos con instrucciones en pantalla (colocar barrenos → cara 1 → voltear →
  capturar 4, 3, 2, 1 con control manual propio → cara 2). "Ir al barreno" sube Z 3 mm antes de moverse; no
  deja capturar con la máquina en movimiento; no deja generar con error mayor al límite salvo que se acepte.
  La sesión se guarda en `<placa>_2caras_sesion.json` junto a los .nc y se retoma al reabrir.
- Ejemplo para probar en simulación: `examples gerber/Gerber_Demo_DosCaras.zip`.
- Probado en la Wegstr real (2026-12-04) con una placa de dos caras (un ATmega328 SMD): calibración
  exacta entre caras y muy buena definición.
- Pendiente: probarlo en una CNC con GRBL real (hoy solo simulador); mapa de alturas guardado por
  cara; línea de comandos.

Plan original:
- 4 barrenos de calibración en la cara 1 (de montaje del diseño o elegidos en la vista previa),
  numerados 1=inf-izq, 2=sup-izq, 3=sup-der, 4=inf-der; volteo horizontal.
- Asistente post-volteo exactamente como lo describes: capturar 4 → predecir y mandar la máquina
  al 3 → ajustar/capturar → con 2 puntos calcular giro+desplazamiento (sin escala ni espejo) →
  predecir 2 → predecir 1 → ajuste final por mínimos cuadrados con error por punto y comparación
  de distancias medidas vs diseño; umbral 0.1 mm con recaptura por punto.
- Aplicar la transformación al G-code de la cara 2; recordatorio de Z0; sondeo propio de la cara 2.
- Sesión persistente por placa (puntos, transformación, mapas de altura) para retomar.
- Pruebas: la matemática de la transformación contra `bascula_cnc.py` (mismos puntos → misma
  rotación/desplazamiento/errores), incluido el volteo.

### Fase E — Repaso y comodidades ✅ repaso (2026-11-04)
- Repaso de pistas (`RepasoProgram` en Cam + `RepasoWindow`/`RepasoCanvas` en la app): lee un
  `.nc` de aislamiento (el nuestro o los de los scripts) y lo separa en trayectorias por bajada;
  clic para marcar anillos completos, Ctrl + arrastrar a lo largo de una trayectoria para una
  sección (solo ese tramo, con el sentido que siguió el ratón; `RepasoSection` con parámetros
  segmento+fracción, para pistas enormes de las que solo falla una parte), Shift + arrastrar
  para zonas (de los no marcados y sin secciones solo sale lo que cae dentro, recorte
  Liang–Barsky por segmento), profundidad propia, mismo encabezado /
  origen / cierre que el original, orden por vecino más cercano, exportar o mandar a la máquina,
  selección persistida en `<archivo>.nc.repaso.json`, fondo opcional. Es el mismo flujo que
  `selector_repaso.html` del detector, ya dentro de la app y también por línea de comandos
  (`tostatronic-cnc repaso archivo.nc --anillos 1,5 --zona x0,y0,x1,y1 --tramo N:x0,y0:x1,y1 --depth 0.12`).
- Pendiente: aplicar el mapa de alturas vigente al repaso (hoy se recalibra o se corre sin mapa),
  atajos de teclado, historial de archivos, chequeos previos al envío.

## 4. Pruebas automáticas

- Protocolo: codificación de paquetes contra casos calculados a mano (bits, signos, Z≥8, husillo).
- Planeador: distancia total en pasos = suma de deltas; límites ±14; velocidades.
- Parser G-code: líneas del sample oficial de Wegstr y de tus .nc.
- Gerber/Excellon: fixtures reales de EasyEDA.
- Trayectorias: comparación contra la salida de tus scripts Python con los mismos insumos.
- Dos caras: transformación rígida (casos con rotación conocida, error esperado), volteo.
- Auto level: celdas elegidas, orden, aplicación de diffs con rampa y backlash (simulador).

## 5. Preguntas abiertas (no bloquean la Fase A)

1. ¿La vista previa debe mostrar también una estimación de tiempo de trabajo?
2. Para el ZIP de EasyEDA: ¿exportas Gerber con el nombre de capas por defecto de EasyEDA Std
   (p. ej. `Gerber_TopLayer.GTL`, `Gerber_BottomLayer.GBL`, `Gerber_BoardOutline.GKO`,
   `Drill_PTH_Through.DRL`)? Si me pasas un ZIP de ejemplo de un diseño tuyo, lo uso como fixture.
3. ¿Quieres que el programa también pueda *exportar* los .nc generados (para archivo), además de
   mandarlos directo? (Asumo que sí; es barato.)
