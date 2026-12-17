# Cómo funciona FastBuilder y qué se midió

Este documento explica por qué un Build All de GeneXus X Ev3 tarda horas en una KB grande, qué se puede acelerar y cómo lo hace el programa. Las mediciones son de una KB real:

| Dato | Valor |
|---|---|
| Objetos de programa | varios miles, más de mil son main |
| Ambiente | C# Web, compilador csc 3.5 |
| Base de la KB | SQL Server 2017 Express |
| Máquina | 4 vCPU, 16 GB de RAM |

## 1. Dónde se va el tiempo

GeneXus guarda tiempos por objeto en `Perf_<modelo>.dat`. Cada línea es `tipo,gen,modelo,clase,id=valor`, donde el valor son ticks desplazados 4 bits: segundos = valor × 16 / 10⁷. Sumados:

| Etapa | Tiempo sumado por objeto |
|---|---|
| Especificación | 8,7 h (procedimientos 5,5 h, web panels 2,3 h, transacciones 0,9 h) |
| Generación | 3,6 h |

Unos pocos objetos tardan varios minutos cada uno en especificarse.

En un Build All real:

- **Especificación:** ~1 h 45 min, con 3,4 procesos de especificación ocupados en promedio, sobre 4 configurados.
- **Generación:** termina ~35 min después.
- **Compilación:** ~1 h. El IDE corre un `bld` por main, y cada uno compila Common si hace falta, su propio dll y los dll de los web objects de su árbol.

## 2. Qué limita la especificación

La especificación ya corre en paralelo. Ev3 lanza procesos `SpecifierDaemon` según `ConcurrentSpecificationInstances` en `%APPDATA%\Artech\GeneXus\10Ev3\Environment.config` y los usa cuando la cola supera 5 objetos.

Midiendo un objeto a la vez, la especificación casi no usa CPU propia: 0,65 núcleos de GeneXus contra 0,78 de SQL Server. El cuello está en la base de la KB:

- SQL Server recibía ~400 consultas por segundo, con ~52.000 lecturas de página por segundo.
- La consulta culpable busca objetos por nombre en `EntityVersion`. Tiene un índice perfecto (`EntityTypeId, EntityVersionName`), pero SQL Server compila el plan con la primera búsqueda, la del usuario al abrir la KB. A partir de ahí recorre el índice agrupado: **4.526 lecturas por búsqueda en vez de ~300**. Eso es *parameter sniffing*.
- Con `ALTER DATABASE SCOPED CONFIGURATION SET PARAMETER_SNIFFING = OFF` en la base de la KB, especificar 40 objetos pasó de 165–186 s a 108 s. Por objeto, de 3,6–4,0 s a 2,2 s, con los mismos warnings y errores.

No conviene lanzar procesos de especificación independientes en paralelo sobre la misma KB: chocan con "Record already exists", índices duplicados y archivos en uso. GeneXus coordina sus daemons con mutex propios, y eso no se puede replicar desde afuera.

## 3. Cómo buildea el programa

### Sin IDE

Usa las tareas MSBuild que trae GeneXus (`Genexus.Tasks.targets`) con el MSBuild de .NET 4 de 32 bits:

```
OpenKnowledgeBase → SetActiveEnvironment → (build) → CloseKnowledgeBase
```

Lo que había que tener en cuenta:

- **gxexec en el PATH:** la compilación ejecuta `gxexec "bld<main>.cs" -r:GxBaseBuilder.dll -arg:csc="…"`. `gxexec.exe` está en `<GeneXus>\gxnet`. El IDE la tiene en el PATH; MSBuild no. Sin eso la compilación falla con FileNotFoundException. El programa agrega `<GeneXus>\gxnet` y `<GeneXus>` al PATH del proceso.
- **BuildOne y BuildAll compilan:** las dos tareas usan las opciones `0x38E0`, que incluyen Compile. `CompileMains` solo agrega compilar todos los mains.

### Una sola pasada para varios mains

La tarea `BuildOne` de GeneXus arma internamente un `BuildArgs` con una **lista** de objetos, pero le pasa uno solo. Cada `BuildOne` tiene un costo fijo medido de **~90 s**, aunque sea un solo objeto:

| Paso | Tiempo |
|---|---|
| Calcular la lista de cambios | ~10 s |
| Cargar objetos a especificar | ~13 s |
| Generar archivos comunes: `GXCFG.WEB`, `client.exe.config`, `gx_entity_list.json`, `bldDevelopermenu.cs`, `runsets.ini` | ~65 s |

El programa trae su propia tarea, `BuildVarios`. Hace exactamente lo mismo que `BuildOne`, con las mismas opciones, pero con todos los objetos juntos, como el "Build With This Only" con selección múltiple del IDE. El costo fijo se paga una sola vez.

Para que MSBuild cargue esa tarea desde fuera de la carpeta de GeneXus, hay una tarea previa, `FBInit`. Registra un `AssemblyResolve` que encuentra las dll de GeneXus ya cargadas. El `AssemblyResolve` propio de `ArtechTask` devuelve null, así que no sirve. Las dos dll van embebidas en el `.exe` y se extraen en `%LOCALAPPDATA%`.

Si la tarea no carga, por ejemplo con otra versión de GeneXus, el programa lo detecta por los errores MSB4062, MSB4018 y similares. En ese caso repite con un `BuildOne` por objeto.

### Red de seguridad de la compilación

Al final corre el `bld` de cada main con `gxexec`, igual que GeneXus. `GxBaseBuilder` compara fechas, así que si el main ya está compilado no hace nada. Si un paso anterior cortó la compilación, la completa. Por ejemplo, "Export roles to GAM", que es de GXflow y usa la base de la aplicación, corta la compilación si falla.

### Objetos sin main

Cada transacción o web panel tiene su propio dll. Lo compila el `bld` de un main que lo tenga en su árbol, y GeneXus deja su `.rsp`. Si ningún main lo incluye, el programa lo compila directo con `csc @objeto.rsp` en la carpeta web: medio segundo. Así se evita el truco de agregarlo a un main comodín con `Objeto.Call()`.

Solo si nunca se compiló, y por lo tanto no tiene `.rsp`, hay que seguir usando ese truco.

## 4. Cómo detecta qué buildear

### Qué cambió

- **Objetos de programa** (procedimientos, transacciones, web panels, data providers): un objeto cambió si su último cambio en la KB es posterior a su última especificación.
  - El último cambio sale de `ModelEntityHistory` del modelo de diseño. Está en **UTC**, e incluye los cambios de sus partes vía `EntityVersionComposition`.
  - La última especificación es la fecha del `.sp1` en `GXSPC<modelo>\GEN<gen>\[Modulo\]Objeto.sp1`.
  - Si no hay `.sp1`, el objeto es nuevo.
- **Atributos, dominios, SDT, tablas y data selectors** cambiados después del último build impactan a los objetos que los usan.

### Quién lo compila

En C# Web Ev3:

- cada main compila su dll con **el código de todos los procedimientos no main que llama**, que se copian en su `.rsp`;
- transacciones y web panels tienen dll propio.

Para encontrar los mains afectados se combinan dos fuentes:

1. **Índice exacto de los `.rsp`:** qué dll incluye `objeto.cs`. Por ejemplo, `procx.cs` aparece en `amain1.rsp`, `amain2.rsp` y otros. Del nombre del `.rsp` sale el objeto dueño:
   - los procedimientos main llevan prefijo `a` (y `h` si son HTTP);
   - el resto de los objetos usa el nombre tal cual;
   - los de módulos se escriben `modulo.nombre`.
2. **Árbol de llamadas de la KB** (`ModelCrossReference`, ReferenceType 1, LinkType 1), recorrido hacia arriba:
   - procedimientos y data providers siguen hacia quien los llama, porque se copian en él;
   - un web object main se marca y corta;
   - un web object no main sigue subiendo hasta los mains. Si no llega a ninguno, va a "compilar directo".

Un objeto es main si su propiedad `IsMain` vale True o si existe su `bld*.cs`. Los web components quedan excluidos.

Ejemplo: un cambio en un procedimiento main da ese mismo main más todos los mains que lo llaman.

Toda la lectura de la KB, con miles de objetos y `.rsp`, tarda pocos segundos.

## 5. Tiempo restante

El programa lee la salida de MSBuild en vivo.

**Fases** que reconoce:

- `========== X started ==========`
- `Specifying X (i of n)`
- `Generating to …`
- `gxexec …`
- `Compiling X...success`

**Cómo estima el resto:**

| Fase | Estimación |
|---|---|
| Especificación | ritmo real de los últimos 40 objetos × los que faltan |
| Cola de generación | ~1 min fijo |
| Compilación (build de cambios) | mains que faltan × tiempo por main |
| Compilación (Build All) | dll pendientes × tiempo por dll. Los pendientes se cuentan al empezar a compilar: los `.rsp` con alguna fuente más nueva que su dll |

Los valores por defecto se reemplazan con el historial de corridas de cada KB (`historial.csv`). Cuanto más se usa, más precisa es la estimación.

En la prueba de 3 objetos, que especificó 26, estimó 2 min 15 s y tardó 2 min 34 s.

## 6. Otros hallazgos

- **Directorio virtual de IIS:** la compilación ejecuta `VirtualDir.exe`. Si el archivo `web\VirtualDirCreated` no coincide con la ruta actual, por ejemplo en una copia de la KB en otra carpeta, intenta crear el directorio virtual de IIS con `appcmd` como administrador. Eso muestra un UAC y, si nadie responde, espera ~2 minutos. En la carpeta original no pasa.
- **Patrones K2B:** se aplican al principio de cada build. En builds chicos tardan menos de un segundo.
- **IDE abierto:** se detecta con `sys.dm_exec_sessions`, porque el IDE se conecta a la base de la KB con program_name "GeneXus X Evolution 3 …" y su PID.
- **Compilador:** sale de `model.ini` (`Compiler=`). En esta KB es csc 3.5, porque el runtime es .NET 2.0.
