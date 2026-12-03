# CNC genéricas con GRBL 1.1

La aplicación maneja, además de la Wegstr, cualquier CNC con firmware
[GRBL 1.1](https://github.com/grbl/grbl) (3018, 1610, 2418 y similares con placa tipo Arduino/"Woodpecker").
Se elige en **Máquina → GRBL 1.1 (genérica)**, con la máquina desconectada; la elección se guarda.

> **Estado:** todo lo descrito aquí está probado contra un simulador del firmware
> (`SimulatedGrbl`, 21 pruebas automáticas). Falta validarlo en una máquina real: la primera vez,
> prueba en el aire (sin broca o con Z alto) y ten la mano en el paro de la máquina.

## Primeros pasos

1. **Máquina → GRBL 1.1 (genérica)**, elige el puerto COM y **Conectar** (o **Buscar**). Al abrir el
   puerto la placa se reinicia y tarda 1–2 s en saludar (`Grbl 1.1h ['$' for help]`).
2. Si arranca en **ALARMA** (máquinas con homing, `$22=1`): pulsa **🔓 Desbloquear** (`$X`) o escribe
   `$H` en la línea de comandos de la consola para hacer homing.
3. Lleva la broca a la esquina de la placa con el jog y pulsa **Cero X Y Z** (o cada eje). El cero se
   guarda dentro de GRBL (`G10 L20`), en el sistema de coordenadas activo (G54 de fábrica).
4. Carga el G-code (o genéralo en **PCB desde Gerber…**; en esa ventana pon el recorrido de tu
   máquina, p. ej. 300 × 180 en una 3018).
5. Conecta la sonda (pin *Probe* de la placa a la pinza sobre el cobre; la broca va a GND por el
   husillo o con otra pinza), deja Z a pocos mm del cobre y pulsa **CALIBRAR ALTURA**.
6. **INICIO**.

## Qué hace cada botón en GRBL

| Acción | Lo que se manda |
|---|---|
| Jog continuo | tramos cortos `$J=G91 G21 X… F…` mientras se mantiene el botón; al soltar, cancelar jog (`0x85`). Solo hay ~0.2 s de movimiento en cola. |
| Jog por pasos / IR A POSICIÓN / IR A CERO | `$J=G91…` / `$J=G90…` (si Z sube, primero Z; si baja, al final) |
| Cero | `G10 L20 P0 X0` (y/o `Y0`, `Z0`) |
| Husillo | `M3 S<rpm>` / `M5` |
| INICIO | el programa, línea por línea, esperando el `ok` de cada una |
| PAUSA / INICIO | `!` (*feed hold*) / `~`. El husillo sigue encendido y GRBL no acepta movimientos manuales. |
| PARADA | `!`, y con la máquina ya quieta, reinicio por software (`0x18`): vacía la cola y apaga el husillo. La posición y los ceros se conservan. El trabajo no se reanuda: INICIO lo empieza de nuevo. |
| PARO DE EMERGENCIA | lo mismo que PARADA, de inmediato y para cualquier operación. *El paro físico de la máquina sigue siendo el paro duro.* |
| Velocidad 10–100 % | porcentaje de avance de GRBL (`0x91`–`0x94`); rápidos a 100 / 50 / 25 %. El jog usa el porcentaje directamente. |
| 🔓 Desbloquear | `$X` |

## El G-code

El programa pasa por el mismo parser que con la Wegstr y se reescribe limpio para GRBL:

- `G0`/`G1`, arcos `G2`/`G3` con I/J (nativos de GRBL), `G4 P<segundos>`.
- Ciclos de taladrado `G73`/`G81`/`G82`/`G83`: GRBL no los tiene, así que se mandan expandidos
  (rápido a XY, rápido a R, taladro a Z con F, regreso).
- `M3`/`M4` → `M3 S…`. **Un `M3` sin `S` no haría girar el husillo en GRBL**, así que se manda con
  la S del programa o, si no trae, con `GrblSpindleRpm` (0 = el máximo de la máquina, `$30`).
- `M6` + `M0` (cambio de herramienta): la máquina termina, se apaga el husillo y queda libre para
  mover y volver a fijar Z0. Con INICIO regresa a la posición de trabajo donde estaba, enciende el
  husillo, espera `GrblSpindleSpinUpS` y continúa.
- `M2`/`M30` terminan; `M47` repite el programa.
- Sin límite de 170 mm/min (ese es de la Wegstr): GRBL recorta el avance a su máximo (`$110`–`$112`).

El avance y la línea "actual" que muestra la ventana van algo adelantados respecto al corte: GRBL
guarda hasta 15 movimientos en su cola. La cruz de la herramienta sí es la posición real.

## Calibración de altura

Misma idea que en la Wegstr: los puntos caen **sobre las trayectorias de corte**, en el orden del
recorrido, con la separación elegida en "Puntos cada".

1. Sube 2 mm y va a X0 Y0.
2. Referencia: baja rápido con `G38.3` hasta tocar, sube 1 mm y vuelve a bajar lento. **Z0 queda
   exactamente en el contacto.**
3. En cada punto: sube 1 mm sobre la superficie recién tocada (2 mm en traslados de 10 mm o más),
   va al punto y baja con `G38.3 … F<GrblProbeFeedMmMin>`. El desnivel sale de la posición exacta
   del contacto que reporta GRBL (`[PRB:…]`).
4. Termina en X0 Y0 Z2 y guarda el mapa junto al G-code (`.nivel.json`).

Durante el trabajo cada corte se parte en tramos de 0.5–1 mm y a cada uno se le suma el desnivel
interpolado en ese punto; los arcos se mandan como tramos rectos. Los rápidos se corrigen en su
punto final.

Se usa `G38.3` (no `G38.2`) para que un sondeo sin contacto no deje a GRBL en alarma: se avisa y se
cancela. Si la sonda **ya estaba en contacto** antes de bajar, GRBL sí da la alarma 4: revisa la
pinza y pulsa Desbloquear.

Una calibración interrumpida no se puede continuar (como sí se puede en la Wegstr): si se pierde la
conexión, GRBL se reinicia al reconectar y pierde su posición.

## Ajustes (`%AppData%\TostatronicCnc\settings.json`)

| Ajuste | Por defecto | Para qué |
|---|---|---|
| `MachineKind` | `Wegstr` | `Wegstr` o `Grbl` (lo cambia el selector) |
| `GrblBaudRate` | 115200 | baudios del puerto |
| `GrblJogFeedMmMin` | 1000 | avance del jog, IR A POSICIÓN e IR A CERO en X/Y, al 100 % |
| `GrblJogFeedZMmMin` | 300 | avance del jog en Z |
| `GrblProbeFeedMmMin` | 60 | avance de bajada de la sonda (más lento = más preciso) |
| `GrblDefaultFeedMmMin` | 100 | avance de corte si el G-code no trae F |
| `GrblSpindleRpm` | 0 | S para `M3` cuando no se indica; 0 = el máximo `$30` |
| `GrblSpindleSpinUpS` | 2 | espera del husillo al reanudar tras un cambio de herramienta |
| `AutoLevelRasterMm`, `AutoLevelSafeZMm`, `TravelXMm`, `TravelYMm`, `GoZeroSafeHeight…` | | comunes a las dos máquinas |

## Cosas a revisar en la máquina

- `$32=0` (modo láser apagado) para fresar; la app avisa si está en 1.
- `$30` = RPM máximas: el CAM de la app pide `S10000`; si `$30=1000`, GRBL lo toma como 100 %.
- Sentido de los ejes (`$3`): X+ a la derecha, Y+ alejándose, Z+ hacia arriba.
- Si la máquina **no tiene homing**, su posición empieza en cero cada vez que se conecta: fija los
  ceros de trabajo en cada sesión.
- La consola acepta cualquier comando: `$$` (ver ajustes), `$H`, `$X`, `$32=0`, `G0 X10`…
