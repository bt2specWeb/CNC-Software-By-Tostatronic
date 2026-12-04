# Tostatronic PCB CNC

**Software libre de escritorio (Windows) para fresar circuitos impresos (PCB) con la CNC [Wegstr](https://www.wegstr.com) —sin su software original— o con cualquier CNC genérica con firmware [GRBL 1.1](https://github.com/grbl/grbl) (3018 y similares).**

![Ventana principal fresando una PCB en modo simulación](docs/img/ventana-principal.png)

Hecho en C# (.NET 8 + WPF), con interfaz en español. Nace de la necesidad de un flujo completo en un solo programa: controlar la máquina, mandar G-code con calibración de altura estilo Wegstr, generar las trayectorias directamente desde los Gerber/Excellon de EasyEDA, Altium o KiCad y fresar placas de dos caras con barrenos de calibración y un asistente paso a paso.

> ⚠️ **Proyecto en desarrollo activo.** Hoy están completas las **Fases A, B, C, D y E** (control de máquina, envío de G-code, calibración de altura, generación de trayectorias desde Gerber con validaciones, placas de dos caras y repaso de pistas, con modo simulación). C se validó con exportaciones reales de EasyEDA Std y de Altium Designer. Las **dos caras se probaron en la Wegstr real el 4 de diciembre de 2026** con resultados excelentes. Con una CNC genérica (GRBL) todo funciona en el programa, pero todavía no se ha probado en una máquina real. Ver el [plan por fases](docs/plan.md).

## Guía visual

Todas las capturas son de la aplicación real corriendo en **modo simulación** (sin máquina conectada), así que puedes reproducirlas tal cual en tu PC.

### 1. La ventana principal

La imagen de arriba muestra un trabajo en curso. Los números marcan cada zona:

| # | Zona | Para qué sirve |
|---|---|---|
| 1 | **Máquina y puerto** | Elige *Wegstr* o *GRBL 1.1 (genérica)* y el puerto COM. *Buscar* encuentra la máquina sola. |
| 2 | **Conectar / Simulación** | Conecta con la máquina. Con *Simulación* marcada no hace falta tener una. |
| 3 | **Posición de trabajo** | Coordenadas X Y Z en mm. Los botones `0` fijan el cero de cada eje; *Cero X Y Z* los tres; *IR A CERO* regresa al origen. |
| 4 | **Ir a posición** | Escribe una coordenada (o una distancia, con *Relativo*) y la máquina va sola. |
| 5 | **Control manual** | Jog con los botones o el teclado (flechas y Re Pág / Av Pág), continuo o por pasos de 0.01 a 10 mm, velocidad y husillo. |
| 6 | **Archivo** | *Cargar G-code*, generar las trayectorias desde los Gerber o abrir el repaso de pistas. |
| 7 | **Trabajo** | INICIO, PAUSA, PARADA y Reiniciar, con el avance, la línea actual y el tiempo. |
| 8 | **Calibración de altura** | Sondea la placa y corrige la Z durante el corte. *Puntos cada* define la separación entre sondeos. |
| 9 | **Vista en vivo** | La trayectoria del G-code: en verde lo ya cortado, en azul lo que falta, la cruz naranja es la herramienta y los puntos son los sondeos. |
| 10 | **Consola** | Lo que va pasando y los avisos. Con GRBL incluye una línea para mandar comandos. |
| 11 | **Paro de emergencia** | Detiene todo y apaga el husillo. |

### 2. Calibración de altura

Con el G-code cargado, la pinza de la sonda en el cobre y Z a pocos mm de la placa, pulsa **CALIBRAR ALTURA**. La máquina toca la placa **sobre las pistas que va a cortar** (los puntos de la vista) y mide el desnivel de cada uno; al terminar queda marcado *Aplicar al trabajo*.

![Calibración de altura sondeando sobre las trayectorias de corte](docs/img/calibracion-altura.png)

### 3. PCB desde Gerber

Convierte el ZIP de fabricación de EasyEDA, Altium o KiCad en los `.nc` de aislamiento, barrenos y contorno. Si un archivo del ZIP no es un Gerber (es binario o de otro formato), se ignora con un aviso y la carga sigue.

![Ventana PCB desde Gerber con la vista previa de la placa](docs/img/pcb-desde-gerber.png)

| # | Paso |
|---|---|
| 1 | **Abrir ZIP** (o una carpeta con los archivos sueltos). |
| 2 | Revisa la **cara** a fresar, la **orientación** y el **recorrido** de tu CNC (100 × 140 en la Wegstr; p. ej. 300 × 180 en una 3018). |
| 3 | Elige el **preset de maquinado** o ajusta ancho de la herramienta, profundidad, pasadas y avances. |
| 4 | **GENERAR** vuelve a calcular las trayectorias. |
| 5 | Elige la carpeta de salida, **guarda** los `.nc` con su reporte y **carga** el que vayas a fresar en la máquina. |
| 6 | **Vista previa** como se ve sobre la CNC: cobre en naranja, pasadas de aislamiento en azul, contorno en rojo; una × roja marca dónde dos redes quedarían unidas. |
| 7 | **Reporte**: qué archivos se usaron, si la placa es de una o dos capas, si se giró, y el resumen de anillos, barrenos y contorno. |

### 4. Repaso de pistas

Si alguna pista no quedó bien, carga el `.nc` de aislamiento, haz clic en las trayectorias que quieres repetir (o encierra una zona con Shift + arrastrar) y exporta solo eso, con el mismo origen.

![Ventana de repaso de pistas con las trayectorias numeradas](docs/img/repaso-pistas.png)

### 5. Con una CNC genérica (GRBL 1.1)

La misma ventana con **Máquina → GRBL 1.1 (genérica)**: aparecen el botón **Desbloquear** y la línea **GRBL »** para mandar comandos (`$$`, `$H`, `$X` o G-code). Guía completa en [`docs/grbl.md`](docs/grbl.md).

![La aplicación controlando una CNC con GRBL 1.1 en simulación](docs/img/grbl.png)

### 6. Placas de dos caras

En **PCB desde Gerber**, el botón **«⇄ Placa de DOS CARAS: asistente paso a paso…»** abre un asistente que te guía, con las instrucciones de cada paso en pantalla.

| # | Paso |
|---|---|
| 1 | **Barrenos de calibración.** El programa coloca 4, uno cerca de cada esquina, en lugares sin cobre en ninguna de las dos caras. Con un clic sobre el dibujo se quitan o se ponen. La broca es configurable (1.0 mm por defecto). |
| 2 | **Cara 1.** Se fresa el aislamiento y se hacen todos los barrenos: los del diseño y los de calibración. |
| 3 | **Voltear.** La placa se voltea de izquierda a derecha, sin mover X0 ni Y0. |
| 4 | **Calibrar el volteo.** Con **«Ir al barreno»** y **«Capturar»** centras la punta en cada barreno de calibración. El programa calcula el giro y el desplazamiento (ajuste por mínimos cuadrados) y avisa si el error pasa de 0.10 mm. |
| 5 | **Cara 2.** El aislamiento y el contorno se generan ya corregidos. |

> ✅ **Probado en la Wegstr real el 4 de diciembre de 2026** con una placa de dos caras (un ATmega328 SMD), con resultados excelentes: calibración exacta entre caras y muy buena definición.
>
> ⚠️ **Con una CNC genérica (GRBL)** el asistente funciona en el programa, pero todavía **NO se ha probado en una máquina real**.

## ¿Por qué?

La Wegstr es una CNC excelente para PCB, pero su software es cerrado y no genera trayectorias: dependes de un CAM externo y de su flujo de trabajo. Este proyecto documenta el protocolo de la máquina mediante ingeniería inversa (solo para interoperabilidad; **no contiene código del software original**) y lo reimplementa desde cero, agregando lo que faltaba:

- Jog por pasos discretos (0.01 / 0.1 / 1 / 10 mm), además del continuo.
- Trabajo reanudable incluso tras un corte de comunicación.
- Modo simulación completo para probar sin la máquina.
- Gerber/Excellon → trayectorias de aislamiento, barrenos y contorno, con vista previa y validación de la placa (una o dos capas, cobre suelto, pads muy juntos, anillos delgados, contorno faltante).
- Giro automático de 90° cuando la placa no cabe en el recorrido de la máquina.
- Repaso de pistas: marcar sobre el dibujo qué anillos o zonas volver a fresar, sin mover el origen.
- Dos caras con asistente paso a paso: fresa y barrena la cara 1, te guía para voltear la placa, calibra el volteo con barrenos que el programa agrega en lugares sin cobre y genera la cara 2 ya corregida. Probado en la Wegstr real (4 de diciembre de 2026); con GRBL todavía no se ha probado en una máquina real.

## Dos máquinas, un mismo programa

En la barra superior se elige la **máquina** (con ella desconectada): **Wegstr** o **GRBL 1.1 (genérica)**. Todo lo demás —CAM desde Gerber, vista en vivo, calibración de altura sobre las pistas, repaso, IR A POSICIÓN— es lo mismo para las dos; solo cambia cómo se habla con la máquina:

| | Wegstr | GRBL 1.1 |
|---|---|---|
| Protocolo | binario propio, 9600 baudios; la PC genera cada paso | G-code por líneas, 115200 baudios; la máquina planea el movimiento |
| Calibración de altura | toque de sonda del firmware Wegstr | sonda de GRBL (`G38.3`, pin *Probe* a la pinza y la broca) |
| Compensación en el trabajo | ±1 paso de Z por comando | cada corte se parte en tramos ≤ 1 mm con su Z corregida |
| Pausa | reanudable, permite mover la máquina | *feed hold* de GRBL: frena al instante, no permite mover; en un M0 (cambio de herramienta) sí |
| Parada | reanudable | frena, vacía la cola y apaga el husillo; INICIO empieza de nuevo |
| Velocidad (10–100 %) | escala los pasos | porcentaje de avance de GRBL (rápidos a 100/50/25 %) |

Detalles, ajustes y primeros pasos con una GRBL: [`docs/grbl.md`](docs/grbl.md).

## El protocolo Wegstr, descifrado

La máquina **no habla GRBL**: usa un protocolo binario propio a 9600 baudios donde la PC manda ráfagas de micro-movimientos en pasos de motor (0.004 mm/paso) y la máquina contesta un byte de estado — incluido el toque de la sonda de Z, con el que hace su calibración de altura punto por punto sobre las pistas. El análisis completo (formato de paquetes, respuestas, control de flujo, autonivelación, G-code soportado) está en [`docs/wegstr-analisis.md`](docs/wegstr-analisis.md).

## Características

- **Conexión**: detección automática del puerto (CH340), keep-alive, consola con tráfico TX/RX opcional.
- **Control manual**: jog continuo con rampa de aceleración o por pasos fijos; también con teclado (flechas y Re Pág/Av Pág); velocidad ajustable en vivo (10–100 %).
- **Ceros de trabajo** por eje o todos; **IR A CERO** con altura segura opcional.
- **Z0 automático al toque**: baja con jog y, al cerrar el circuito de la sonda (pinza al cobre), la máquina se detiene sola y el programa fija Z0 en el contacto; queda bloqueado bajar más hasta subir Z.
- **Husillo** encendido/apagado, con detección de sobrecarga y del botón físico de la máquina.
- **G-code**: carga de `.nc`/`.gcode` (G0/G1/G2/G3 con I/J, ciclos G73/G81–G83, G4, M0/M2/M3/M4/M5/M6/M30/M47, F máx 170 mm/min), barra de progreso, línea actual, tiempo transcurrido.
- **Pausa / reanudar / parada**: si mueves la máquina durante la pausa, al reanudar regresa primero en XY y luego en Z; un timeout de comunicación deja el trabajo en pausa reanudable, no lo pierde.
- **Cambio de herramienta guiado** (M6 + M0).
- **Paro de emergencia** siempre visible: corta el flujo de paquetes (la máquina termina a lo más ~0.17 mm) y apaga el husillo. *El botón físico del equipo sigue siendo el paro duro.*
- **Calibración de altura (auto level) estilo Wegstr**: con el G-code cargado, sondea la placa **sobre las trayectorias de corte reales** (rejilla de 1 mm sobre las pistas, no una malla ciega), toma la referencia en X0 Y0 y durante el trabajo ajusta Z celda a celda (±1 paso por comando en cortes, desnivel completo en las bajadas, compensación de backlash de Z). El mapa se guarda junto al G-code (`.nivel.json`).
- **PCB desde Gerber (CAM integrado)**: abre el ZIP de fabricación que exporta **EasyEDA, Altium Designer o KiCad** (o una carpeta con los archivos sueltos) y genera el aislamiento (offsets de la unión del cobre, N pasadas), los barrenos (brocas agrupadas 0.8/1.0/1.2 o broca única) y el contorno (por fuera, pasadas de 0.3 mm), con el mismo origen y formato de G-code del flujo probado de Tostatronic: X0 Y0 = esquina inferior izquierda vista desde el cobre (cara inferior en espejo; la superior sin espejo), Z0 = cobre. Incluye vista previa 2D con las pasadas al ancho real de la herramienta, presets editables, carga directa del .nc a la máquina y un reporte de validación que se guarda junto a los .nc. Parser propio de Gerber RS-274X (aperturas estándar y macros, arcos, regiones, polaridad, pulgadas con ceros finales omitidos, `G54Dnn` y códigos D modales como los de Altium) y Excellon (también el que exporta Altium); el taladro también puede venir como Gerber (`PTH_Drill.gbr` de Altium). Un archivo que no es Gerber (binario o de otro formato) se ignora con un aviso en vez de detener la carga.
- **Validación de la placa** antes de fresar: detecta si es de **una capa** (la cara que trae pistas; la otra solo proyecta los pads pasantes) o de dos, y elige la cara a fresar; descarta y avisa del **cobre suelto** lejos de la placa (una pista olvidada fuera del diseño agrandaría la placa); marca en la vista previa con una × roja **dónde dos redes quedan más cerca que el ancho efectivo** de la V-bit (ahí el aislamiento no las separa); avisa de barrenos fuera del cobre y de pads con **anillo de cobre** menor a 0.25 mm; si no hay capa de contorno usa el rectángulo del cobre más un margen configurable.
- **Orientación**: si la placa no cabe en el recorrido de la máquina (configurable, por defecto 100 × 140 mm) pero sí girada, la **gira 90°** sola (también se puede forzar o impedir); los archivos salen con sufijo `_girada` y lo dicen en el encabezado. Si no cabe de ninguna forma, avisa.
- **Placas de dos caras** (asistente de 5 pasos, desde *PCB desde Gerber*): el programa agrega hasta 4 **barrenos de calibración**, uno cerca de cada esquina, en lugares sin cobre en ninguna de las dos caras (con clic se quitan o se ponen; broca configurable, 1.0 mm por defecto). La cara 1 lleva el aislamiento y todos los barrenos. Se voltea la placa de izquierda a derecha sin mover X0/Y0 y, con «Ir al barreno» y «Capturar», se centra la punta en cada barreno; el programa calcula giro y desplazamiento por mínimos cuadrados y avisa si el error pasa de 0.10 mm. La cara 2 (aislamiento y contorno) sale ya corregida. Probado en la Wegstr real; con GRBL, solo en simulación.
- **Repaso de pistas** (ventana propia, o desde el CAM con el aislamiento recién generado): carga un `.nc` de aislamiento (el de la app o los de `pcb_cnc.py` / `detector_cnc.py`), dibuja sus trayectorias numeradas y deja **marcar con clic** las que hay que volver a fresar, **quedarse con una sección** de una pista enorme (Ctrl + arrastrar a lo largo de ella: solo sale ese tramo, p. ej. el centro donde la placa se pandea) o **encerrar zonas** (Shift + arrastrar) de las que solo sale lo que queda dentro; se exporta un `<archivo>_seleccion.nc` con el mismo encabezado, origen y cierre que el original, a la profundidad que se pida, y se puede mandar directo a la máquina. La selección se guarda junto al archivo (`.repaso.json`). Admite un segundo `.nc` de fondo para ubicarse.
- **Línea de comandos** (`tostatronic-cnc gerber <zip> [--salida DIR] [--cara] [--girar] [--recorrido 100x140] [--margen 2] ...` y `tostatronic-cnc repaso <archivo.nc> --anillos 1,5 --zona x0,y0,x1,y1 --tramo 92:80,40:80,90 --depth 0.12`) para convertir desde un script, con el mismo reporte.
- **CNC genéricas con GRBL 1.1**: conexión con detección del firmware, jog continuo y por pasos (`$J=`), ceros (`G10 L20`), husillo, trabajos con *feed hold*, cambio de herramienta, calibración de altura con `G38.3`, botón **Desbloquear** (`$X`) y línea de comandos para `$$`, `$H` o cualquier G-code. Ver [`docs/grbl.md`](docs/grbl.md).
- **Modo simulación**: un firmware falso ejecuta los paquetes a la cadencia real, con placa simulada (ligeramente inclinada, para que la calibración tenga algo que medir) y sonda funcional, para probar todo sin hardware.

## Instalar

1. Entra a [**Releases**](https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic/releases/latest) y descarga **`TostatronicCNC-Setup.exe`**.
2. Ábrelo y sigue el asistente. No pide permisos de administrador ni tener .NET instalado. Si Windows muestra «Windows protegió su PC», pulsa *Más información → Ejecutar de todas formas* (el instalador no lleva firma digital de pago).
3. Listo: el programa queda en el menú Inicio, con una carpeta **Ejemplos** (G-code y Gerber) para probar en modo simulación.

**Se actualiza solo.** Cada vez que abres el programa revisa si hay una versión nueva y te ofrece instalarla; tu configuración se conserva. Detalles y cómo se publica una versión en [`docs/instalador.md`](docs/instalador.md).

## Compilar y correr

Solo si quieres modificar el código; para usarlo basta el instalador de arriba.

Requisitos: Windows, [.NET SDK 8](https://dotnet.microsoft.com/download) o superior. Para la máquina real, el driver CH340 (viene con el software original de Wegstr).

```powershell
git clone https://github.com/jorgeAlvaradoBeep/CNC-Software-By-Tostatronic.git
cd CNC-Software-By-Tostatronic
dotnet run --project "src/Tostatronic.Cnc.App"
```

Pruebas:

```powershell
dotnet test
```

Primer vuelo sin máquina: marca **“Simulación”**, pulsa **Conectar**, baja Z con el jog hasta el toque (la placa simulada está 5 mm abajo), carga un `.nc` de [`examples gcode/`](examples%20gcode/) y pulsa **CALIBRAR ALTURA**: verás a la "máquina" sondear las pistas y medir la inclinación de la placa simulada antes de correr el trabajo compensado.

Convertir sin abrir la app (deja los `.nc` y `<placa>_reporte.txt` junto al ZIP, o en `--salida`):

```powershell
dotnet run --project src/Tostatronic.Cnc.Cli -- gerber "C:\ruta\PCB_MiPlaca.zip" --salida "C:\ruta\gcode"
```

La app también acepta argumentos: `Tostatronic.Cnc.App.exe archivo.nc` lo carga en la máquina, `--repaso archivo.nc` abre el repaso de pistas con ese archivo y `--gerber placa.zip` abre *PCB desde Gerber* con ese ZIP (o carpeta).

## Estructura

```
src/Tostatronic.Cnc.Core   protocolo binario Wegstr y protocolo GRBL, planeador de pasos, parser de
                           G-code, un controlador por máquina (misma interfaz), calibración de
                           altura, simuladores de las dos máquinas
src/Tostatronic.Cnc.Cam    parsers de Gerber/Excellon, carga y validación de la placa, geometría
                           (Clipper2), generación de aislamiento/barrenos/contorno con giro, presets,
                           emisión de G-code, reporte, repaso de pistas (selección y recorte)
src/Tostatronic.Cnc.Cli    línea de comandos: gerber → .nc + reporte, repaso sin interfaz
src/Tostatronic.Cnc.App    interfaz WPF (español): control, CAM con vista previa, repaso de pistas,
                           asistente de dos caras
tests/                     pruebas xUnit (usan los G-code reales de "examples gcode")
docs/                      análisis del protocolo Wegstr, guía de GRBL y plan del proyecto
examples gcode/            G-code real de PCB fabricadas con este flujo
examples gerber/           Gerber de ejemplo para la ventana "PCB desde Gerber"
```

## Hoja de ruta

| Fase | Contenido | Estado |
|---|---|---|
| A | Conexión, jog, ceros, husillo, envío de G-code, simulador | ✅ |
| B | Calibración de altura estilo Wegstr (sondeo sobre las pistas) | ✅ |
| C | Gerber/Excellon (EasyEDA, Altium, KiCad) → aislamiento, barrenos y contorno, vista previa 2D, validaciones, giro 90° | ✅ |
| D | Dos caras con barrenos de calibración (asistente de volteo, ajuste por mínimos cuadrados) | ✅ probado en la Wegstr (2026-12-04); con GRBL falta probarlo en una máquina real |
| G | CNC genéricas con GRBL 1.1 (misma app, selector de máquina) | ✅ en simulación; falta validarlo en una máquina real |
| E | Repaso de pistas por anillo y por zona, línea de comandos | ✅ (falta historial de archivos y chequeos previos al envío) |

## Aviso

Este software controla una máquina-herramienta real. Úsalo bajo tu propio riesgo, nunca dejes la máquina sin supervisión y verifica los recorridos en modo simulación antes de cortar. El soporte de GRBL está probado contra un simulador del firmware, todavía no en una máquina real: en el primer uso ten la mano en el paro de la máquina. El proyecto no está afiliado a Wegstr ni a GRBL; el análisis del protocolo se hizo únicamente para lograr interoperabilidad con hardware propio.

## Licencia

[MIT](LICENSE): puedes usarlo, modificarlo y distribuirlo libremente conservando el aviso de autoría.

---

Hecho por **Tostatronic** (Jorge Alvarado) con ayuda de Claude.
