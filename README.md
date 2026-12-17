# FastBuilder

Programa de Windows (un solo `.exe`) para buildear una KB de **GeneXus X Ev3** sin abrir el IDE. Muestra en todo momento cuánto falta.

- **Build de lo modificado:** detecta qué objetos cambiaron desde su última especificación y calcula qué mains hay que buildear. Por ejemplo, si cambiás un procedimiento, marca todos los mains que lo incluyen. Después los buildea todos en una sola pasada.
- **Objetos sin main**, como transacciones que no llama ningún main: los compila directo con su `.rsp`. No hace falta agregarlos a un main comodín.
- **Build All / Rebuild All** con avance, tiempo restante y hora estimada de fin.
- **Datos útiles durante el build:**
  - fase y objeto que se está especificando, con su tiempo histórico;
  - especificados, generados y compilados;
  - CPU de GeneXus y de SQL Server, RAM libre;
  - objetos más lentos, warnings, errores y log completo.

## Requisitos

- Windows con .NET Framework 4.x (ya lo tenés si tenés GeneXus).
- GeneXus X Ev3 instalado. El programa lo detecta solo y, si no, te deja elegir la carpeta.
- Acceso al SQL Server de la KB con tu usuario de Windows, que es lo mismo que usa el IDE.

No hay que instalar nada: copiá `FastBuilder.exe` a cualquier carpeta y ejecutalo.

## Uso

1. Podés dejar la KB abierta en el IDE. Solo no buildees desde el IDE mientras corre FastBuilder: si detecta un build de GeneXus en curso, avisa.
2. Abrí `FastBuilder.exe` y elegí la carpeta de la KB, la que tiene `knowledgebase.connection`. El ambiente y GeneXus se detectan solos y quedan recordados.
3. Elegí qué hacer:
   - **Cambios: build de lo modificado.** A la izquierda aparecen los objetos modificados después de su última especificación. Por defecto solo los de los últimos 7 días; lo pendiente más viejo queda oculto y se ve con «Todo lo pendiente». A la derecha, los mains que hay que buildear, ya marcados. Podés desmarcar lo que no quieras o agregar un objeto a mano escribiendo su nombre (`Modulo.Objeto` si está en un módulo). Después tocá **Buildear mains marcados**.
   - **Build completo:** Build All, lo de siempre después de un Update All, o Rebuild All.
4. La pestaña **Progreso** muestra fase, porcentaje, transcurrido, restante, hora de fin, objeto actual, CPU y errores. Al terminar aparece un resumen y el aviso en la barra de tareas.

En la lista de mains, los colores significan:
- **Celeste:** objeto sin main que se compila directo con su `.rsp`.
- **Amarillo:** objeto sin main que nunca se compiló, porque no tiene `.rsp`. Ese sí hay que agregarlo a un main, por ejemplo un main comodín con `Objeto.Call()`. El programa igual lo especifica y genera.

Si son muchísimos mains, por ejemplo después de un Update All grande, el programa sugiere hacer Build All.

## Pestaña Optimización

Muestra el estado de SQL Server y de GeneXus, y ofrece un botón para desactivar el *parameter sniffing* en la base de la KB:

- **Qué hace:** es una configuración de SQL Server para esa base. No cambia datos.
- **Cuánto mejora:** medido en una KB real grande, especificar 40 objetos pasó de 165–186 s a 108 s.
- **Cómo se revierte:** con el otro botón.
- **Qué necesita:** permisos sobre la base. Pide confirmación antes de aplicar.

También sugiere subir los procesos de especificación en paralelo (Tools > Options > Build) si tenés más núcleos que procesos.

## Dónde guarda cosas

| Qué | Dónde |
|---|---|
| Logs de cada build, `.msbuild` generado y resumen | `%LOCALAPPDATA%\FastBuilder\<KB>\logs\` |
| Historial de tiempos, con el que ajusta las estimaciones | `%LOCALAPPDATA%\FastBuilder\<KB>\historial.csv` |
| Tareas MSBuild propias, que se extraen solas del `.exe` | `%LOCALAPPDATA%\FastBuilder\tareas\` |
| Preferencias: KBs recientes, ambiente y GeneXus elegidos | `%APPDATA%\FastBuilder\settings.txt` |

## Línea de comandos

```
FastBuilder.exe --analizar --kb C:\Models\MiKB [--objeto NombreObjeto] [--salida analisis.txt]
FastBuilder.exe --build mains --kb C:\Models\MiKB [--mains auto|Obj1,Obj2] [--salida log.txt]
FastBuilder.exe --build all --kb C:\Models\MiKB
FastBuilder.exe --build rebuild --kb C:\Models\MiKB
```

Opciones:
- `--desde <días>|todo`: qué cambios mirar (por defecto los últimos 7 días).
- `--ambiente "Nombre"`: elige el ambiente; si no se indica, toma el de actividad más reciente.
- `--gx <carpeta>`: indica la instalación de GeneXus.
- `--buildone`: fuerza el modo lento, con un BuildOne por objeto.

Código de salida: 0 si terminó bien, 1 si hubo errores, 3 si se canceló.

`--analizar --objeto X` sirve para preguntar qué mains compilan un objeto sin buildear nada.

## Qué hace y qué no

- **No modifica objetos de la KB.** Ejecuta las mismas tareas de build de GeneXus que el IDE:
  1. abrir la KB;
  2. elegir el ambiente;
  3. un "Build with these only" con los objetos marcados (los cambiados y sus mains), sin arrastrar el resto del árbol de llamadas.
- Genera y compila en la carpeta del ambiente, igual que el IDE.
- Corre los mismos pasos que corren en el IDE: exportar roles a GAM, actualizar el web.config, permisos de GAM.
- Si una versión de GeneXus no acepta la tarea de una sola pasada, repite solo con un BuildOne por objeto, que es más lento pero equivalente.
- Al final corre el `bld` de cada main con `gxexec`. Si GeneXus ya lo compiló no hace nada. Si algo cortó la compilación, la completa.
- Cancelar corta el build. Los objetos a medio generar se regeneran en el próximo build.

## Compilar desde el código

`build.cmd` compila todo. Necesita:
- el compilador Roslyn de Visual Studio 2017 o posterior, o de Build Tools;
- GeneXus X Ev3 instalado, porque la tarea MSBuild propia se compila contra sus dll y después queda embebida en el `.exe`.

```
build.cmd ["C:\Program Files (x86)\Artech\GeneXus\GeneXusXEv3"]
```

Cómo funciona por dentro y qué se midió: [docs/COMO-FUNCIONA.md](docs/COMO-FUNCIONA.md).
