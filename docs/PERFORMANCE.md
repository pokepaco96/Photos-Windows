# Rendimiento

## Versión 0.3.0 en Windows 11 (medido, 2026-12-26)

Equipo: i5-12400F (6 núcleos, 12 hilos), 32 GB, RX 6700 XT, SSD SATA, monitor de 75 Hz, Windows 11 22631, .NET 10, Release. Datos sintéticos. «Antes» es la 0.2.0 (`98ecce6`), medida con el mismo programa y los mismos datos, alternando las dos versiones.

```
dotnet run -c Release --project tools/perf-lab -- compare --before <PerfLab.exe de otra versión> --after <PerfLab.exe> --data <datos> --work <carpeta> --rounds 5 --reps 5 --json salida.json
```

**Operaciones** (mediana de 5 rondas de 5 repeticiones, sin contar el calentamiento):

| Operación | 0.2.0 | 0.3.0 | Meta |
|---|---|---|---|
| Editor: mover un control (1600×1200, todos los controles) | 47,1 ms | 3,1 ms | 10 ms |
| Visor: JPEG de 12 MP sin caché, a 2048 px | 140 ms | 32 ms | 60 ms |
| Exportar editada de 12 MP con nitidez | 264 ms | 159 ms | 190 ms |
| Exportar 40 editadas / 300 originales | 10,4 s / 972 ms | 1,83 s / 558 ms | |
| Importar 4.000 fotos pequeñas sin mover | 2.612 ms | 985 ms | 2.000 ms |
| 300 miniaturas de 12 MP, PC libre | 1.199 ms | 411 ms (730/s) | 550/s |
| 300 miniaturas de 12 MP, mientras se usa la app | 1.210 ms | 910 ms | |
| Consulta de la cuadrícula, 50.000 / 100.000 | 120 / 236 ms | 68 / 132 ms | 80 ms |
| Siguientes miniaturas pendientes, 50.000 / 100.000 | 12,2 / 13,1 ms | 0,11 / 0,13 ms | 1 ms |
| Buscar similares, 50.000 / 100.000 | 110 / 266 ms | 80 / 205 ms | sin empeorar |
| Lista de 200 álbumes, 50.000 / 100.000 | 2.443 / 3.689 ms | 18 / 25 ms | 50 ms |
| Búsqueda, 50.000 / 100.000 | 2,3 / 7,0 ms | 2,2 / 7,1 ms | |
| Agrupar 10.000 rostros | 922 ms | 507 ms | |
| Leer 4.000 miniaturas de la caché | 37,1 ms | 22,8 ms | |

La calidad es la misma: donde el cálculo no ha cambiado, los píxeles son idénticos, y donde sí (tono y redimensionado) difieren como mucho en 1 nivel de 255 por canal. Lo comprueban `ExactRenderTests`, `ToneVectorTests` y `ResampleTests`.

**La app, con una biblioteca de 4.000 fotos:**

| | 0.2.0 | 0.3.0 | Meta |
|---|---|---|---|
| Desde que empieza a cargar hasta la cuadrícula | 546 ms | 256 ms | 400 ms |
| Desde el doble clic hasta la primera foto en pantalla | 922 ms | 636 ms | |
| Primer arranque desde una carpeta nueva, lo mismo | 4,0 s | 1,4 s | |
| Editor: de mover un control a verlo | 107 ms | 22 ms | |
| Abierta y sin uso, 40 s: procesador | 31 ms | 0 ms | |

**La app con 50.000 y 100.000 fotos**, 5 rondas alternadas (la rueda, 15 y 20; «parada» es lo que tarda como mucho en responder la ventana):

| | 50.000: 0.2.0 | 0.3.0 | 100.000: 0.2.0 | 0.3.0 |
|---|---|---|---|---|
| Desde el doble clic hasta la primera foto | 1,1 s | 684 ms | 1,4 s | 746 ms |
| Saltar a otra fecha: hasta ver las fotos (media de 60) | 58 ms | 59 ms | 60 ms | 62 ms |
| Rueda: tiempo por fotograma, p95 | 16,2 ms | 16,4 ms | 16,4 ms | 16,5 ms |
| Rueda: tiempo por fotograma, p99 | 22,8 ms | 22,1 ms | 23,4 ms | 23,9 ms |
| Arrastrar la barra: p95 por fotograma | 13,7 ms | 13,7 ms | 13,7 ms | 13,7 ms |
| Ctrl+A: ventana parada | 18,2 s | 19 ms | 37,1 s | 23 ms |
| Marcar todas favoritas: ventana parada | 34 ms | 33 ms | 87 ms | 34 ms |
| Agrupar por meses: ventana parada | 13,0 s | 38 ms | 50,9 s | 41 ms |
| Agrupar por años: ventana parada | 34 ms | 19 ms | 58 ms | 36 ms |
| Buscar: ventana parada (con 100.000, 20 rondas) | 44 ms | 40 ms | 57 ms | 40 ms |
| Eliminar 1.000: ventana parada | 312 ms | 32 ms | 306 ms | 38 ms |
| Memoria al terminar todo lo anterior | 403 MB | 345 MB | 515 MB | 391 MB |
| Memoria máxima | 421 MB | 355 MB | 518 MB | 410 MB |

La rueda va al máximo que se puede girar: 600 píxeles cada 10 ms. La pantalla da un fotograma cada 13,3 ms.

**Una hora de uso seguido** (cuadrícula, fotos, vídeos, editor, importaciones, secciones, favoritos y deshacer; 66 vueltas): la app no se cerró, y la ventana contesta en 2 ms (p95). En los últimos 20 minutos los hilos no suben, los descriptores suben un 0,3 % por minuto y la memoria 1 MB por minuto. En otra pasada la app se cerró a los 12 minutos: un objeto de Windows liberado a mano dejaba inservible al siguiente. Está corregido y comprobado con 4.000 imágenes seguidas (antes fallaban 95, ahora ninguna), pero la hora entera no se ha repetido después del arreglo.

**Funciones nuevas**, con 50.000 / 100.000 fotos y siempre fuera del hilo de la ventana:

| | 50.000 | 100.000 |
|---|---|---|
| Barra de años y meses | 0,2 ms | 0,6 ms |
| Sugerencias al buscar: la primera tecla tras un cambio / las demás | 66 / 0,03 ms | 122 / 0,03 ms |
| Página de palabras clave | 9 ms | 10 ms |
| Portada y número de fotos de un álbum inteligente | 1 a 16 ms | 1 a 32 ms |

### Qué ha hecho falta
- **Quitar trabajo.** El editor codificaba y volvía a leer un JPEG en cada movimiento; importar abría una transacción por foto (ahora se agrupan, ADR-0019); la lista de álbumes hacía dos subconsultas por álbum; el lector preparaba hasta 400 metadatos que nadie usaba; varias páginas preguntaban al catálogo cada 3 s.
- **Redimensionado propio** (`Resampler`): los mismos pesos que Skia, con vectores y en paralelo. 2520 → 2048 en 1 ms en vez de 10. Los JPEG se descodifican al tamaño justo según la forma de la foto y del recorte.
- **Tono con tablas y vectores** (`ToneProcessor`): las curvas se calculan una vez por receta, en tablas, y el resto son instrucciones de 256 bits, con una ruta normal para los procesadores que no las tienen.
- **Vista previa del editor en la tarjeta gráfica** (ADR-0020, con la comparación de C#, Rust y GPU). `PHOTOSWINDOWS_NO_GPU=1` la desactiva.
- **Miniaturas pequeñas en un solo archivo** (`small.db`) en vez de una por foto, y un número de trabajos que sube con el PC libre y baja en cuanto el usuario toca algo.
- **Lectura de archivos con memoria reutilizada** (`PooledFileReader`): importar pide la mitad de memoria (576 → 309 MB para 4.000 fotos).
- **Mosaicos creados al verse** (`LazyPicture`, `TileGridLayout`) y cuadrícula conservada al salir de una sección (`RecentGrids`): volver a «Todas las fotos» con 50.000 no pregunta otra vez al catálogo.
- **Textos de Windows recordados** (`Loc`): cada mosaico pedía los suyos otra vez al aparecer.
- **Compilación anticipada** (ReadyToRun): primera foto 978 → 696 ms, a cambio de 50 MB más en disco (375 MB). La versión compuesta (402 MB) arrancaba en 3,6 s la primera vez: descartada. La app abre además sus bibliotecas en otro hilo mientras se crea la ventana (`StartupLibraries`; el escenario S01 avisa si la lista se queda vieja).
- **Recolector de memoria**: `GCConserveMemory=7` devuelve la memoria de las fotos grandes (900 → 270 MB tras ver 120 fotos de 12 MP).
- **Lo que se quedaba con el uso**: la etiqueta de cada control deslizante, cada menú de importar nuevo y, a veces, un reproductor de vídeo entero. Se han quitado, y por eso el valor de cada ajuste se ve ahora junto a su nombre.
- **Montón de Windows moderno** (`SegmentHeap`, en el manifiesto de la app): WinUI pide y devuelve cientos de miles de bloques pequeños y el montón antiguo dejaba cada vez más huecos entre ellos. Con el mismo cuarto de hora de uso, 462 → 378 MB. El arranque y el cierre tardan lo mismo.

### Probado y descartado
- Memoria intermedia de SQLite de 32 MB y `mmap`: menos del 10 %, dentro del ruido. Un índice que cubre la consulta de la cuadrícula: 13 ms menos, 5 MB más y un 30 % más lento al guardar.
- `TieredPGO=0`, recolector no concurrente, umbral de objetos grandes de 2 MB: sin mejora. Generación 0 de 64 MB: gana en las paradas largas, pero solo se puede poner con una variable de entorno.
- Rust: ninguna operación completa gana un 20 % a la mejor versión en C#.
- Entregar antes las miniaturas al saltar a otra fecha: poner la imagen antes de que esté descodificada (68 ms en vez de 64), leerla en el hilo de la ventana (81 ms) o pedirla mientras se colocan los mosaicos (66 ms). Están listas a los 30 ms, pero no salen hasta que Windows termina el fotograma en curso.
- Leer por adelantado las miniaturas en la dirección del desplazamiento: hasta 200 muescas de rueda por segundo no se ve ningún hueco, así que no hay nada que ganar.

### Límite conocido
Al volver a una sección con 50.000 fotos o más, y mientras se crea la ventana, queda alguna parada de entre 50 y 110 ms (en la 0.2.0, hasta 214). Son recolecciones de memoria: WinUI obliga a tener un objeto por cada día con fotos (4.381 en esa biblioteca) y el recolector los recorre todos con la ventana detenida. Se probaron cinco caminos: crear menos elementos por mosaico, conservar las filas, varios ajustes del recolector, soltar la fuente al salir y agrupar por años (la mitad de tiempo, que es lo que señala la causa).

## Catálogo (medido)

Prueba: `tests/PhotosWindows.Integration.Tests/PerformanceTests.cs` (`dotnet test --filter Category=Performance`).
Biblioteca sintética (sin archivos de imagen): mide la base de datos y la capa de consultas que usan la cuadrícula, la búsqueda y los álbumes inteligentes.
Entorno de la medición: contenedor Linux x64 de 4 vCPU, .NET 10.0.403, build Release, 2026-11-06. Segunda ejecución de cada consulta (en caliente).

| Operación | 10.000 elementos | 50.000 elementos |
|---|---|---|
| Sembrado + reconstrucción FTS | 1,0 s | 4,1 s |
| Cronología completa (todas las filas, por fecha) | 73 ms | 254 ms |
| Recuento | < 1 ms | 2 ms |
| Favoritos | 7 ms | 96 ms |
| Búsqueda «beach» (FTS) | 4 ms | 22 ms |
| Búsqueda «2019 video» (fecha + tipo) | < 1 ms | 2 ms |
| Búsqueda por nombre «IMG_0042» | 2 ms | 7 ms |
| Álbum inteligente (palabra clave + cámara + ubicación) | 7 ms | 86 ms |
| Consulta por área GPS | 8 ms | 94 ms |
| Estadísticas | 7 ms | 95 ms |
| Memoria por fila de cuadrícula (`AssetSummary`) | ~184 B | ~183 B |

Extrapolación: 100.000 elementos ≈ 18 MB de filas en memoria y ~0,5 s para cargar la cronología completa; los bitmaps no se cargan hasta que una celda es visible (virtualización), por lo que la memoria de imágenes depende del tamaño de la ventana, no del tamaño de la biblioteca.

Los límites de la prueba son techos generosos (1,5 s por cada 10.000 elementos) para detectar regresiones en CI.

## Versión 0.2.0 en Windows 11 (medido, 2026-12-24)

Equipo: Windows 11 22631, 12 hilos, SSD SATA, .NET 10, Release. Datos sintéticos. «Antes» es el commit `bcfb9d1`, medido con el mismo programa.

**Catálogo** (`tools/import-bench catalog --items N --work DIR`):

| Operación | 10.000 antes | 10.000 ahora | 50.000 antes | 50.000 ahora |
|---|---|---|---|---|
| Consulta de la cuadrícula | 54 ms | 33 ms | 206 ms | 125 ms |
| Buscar similares | 145 ms, 83 MiB | 35 ms, 3 MiB | 3.868 ms, 2.605 MiB | 108 ms, 15 MiB |
| Vaciar la caché de miniaturas (catálogo) | 21,3 s | 1,4 s | 9,4 s | 0,3 s |
| Verificar con todos los archivos desconectados | 7,3 s | 1,3 s | 28,2 s | 0,9 s |
| Preparar el borrado de media biblioteca | 95 ms | 20 ms | 470 ms | 95 ms |
| Reordenar una foto en un álbum de 2.000 (dos movimientos) | 41 ms | 11 ms | 22 ms | — |

Las operaciones que escriben mucho varían bastante entre ejecuciones por las pausas del SSD. Vaciar media papelera, por ejemplo, tardó 0,7 s antes y 1,7 s después con 10.000, y 1,8 s y 1,1 s con 50.000: no se cuenta como mejora.

**Importar 4.000 fotos pequeñas sin mover**, 4 trabajadores, tres rondas alternadas: 6,2 / 6,2 / 6,2 s antes; 4,1 / 4,6 / 4,0 s ahora. Los trabajadores hacen cola para escribir en el catálogo: la espera más larga medida bajó de entre 1 y 20 s a menos de 0,2 s.

**Imagen** (JPEG de 12 MP; las salidas reescaladas son idénticas byte a byte):

| Operación | Antes | Ahora |
|---|---|---|
| Vista previa del editor al mover un control | 80 ms | 30 ms |
| Exportar editada a tamaño completo, con enfoque | 552–565 ms | 283 ms |
| Píxeles ya decodificados (HEIC) a 2048 px, sin contar la decodificación HEVC | 123–125 ms | 98 ms |
| Memoria máxima del programa de prueba | 732 MiB | 317–455 MiB |

**Selección por arrastre** en una biblioteca de 4.000 fotos y 421 grupos: 0,08 ms por fotograma (mediana), 0,8 ms (p95), con la cuadrícula desplazándose a unos 75 fotogramas por segundo.

## Personas: inferencia local (medido)
Prueba `End_to_end_groups_the_same_people_and_measures_speed`: 5 retratos de la NASA (~1024×1280), 6 rostros, decodificación a 1600 px + detección YuNet a dos escalas + descriptor SFace por rostro, 2 trabajadores, CPU.

| Entorno | Tiempo por foto (todo incluido) |
|---|---|
| CI `windows-latest`, 2 vCPU, 2026-11-07 | 164 ms |
| CI `ubuntu-latest`, 2 vCPU, 2026-11-07 | 281 ms |
| Contenedor Linux, 4 vCPU, 2026-11-07 | 140 ms |

Extrapolación lineal de lo medido, no una medida: 10.000 fotos ≈ 25–50 min con 2 vCPU. Falta medirlo en un PC con Windows 11 y con una biblioteca grande. La agrupación (en memoria, 128 valores por rostro) y la base de datos no son el cuello de botella con estas cantidades; falta medir 10.000 rostros sintéticos (pendiente).
## Lugares (medido)
Máquina: contenedor Linux de CI, Intel Xeon @ 2,10 GHz, 4 núcleos, .NET 10.0, Release salvo indicación. Método: `Stopwatch`, media de 5 renders tras uno de calentamiento; agrupación repetida 3 veces en un programa aparte.

| Operación | Resultado |
|---|---|
| Render del mapa 1600×1000, mundo (zoom 2,0) | 21,7 ms/frame (Debug, `MapRendererTests`) |
| Render del mapa 1600×1000, región (zoom 6,8) | 14,3 ms/frame (Debug) |
| Agrupar 100 000 puntos uniformes en el mundo, nivel 2 / 6 / 10 | ~15 / ~65 / ~150 ms (Release, peor caso: puntos dispersos) |
| Carga del mapa base | 367 KB comprimidos, 104 180 vértices |

No medido aún: tiempos de la página en Windows con 10k/50k/100k fotos reales (pendiente de la fase de rendimiento).

## Recuerdos (medido)
Máquina: contenedor Linux, Intel Xeon @ 2,10 GHz, 4 núcleos, .NET 10.0, compilación **Debug** (`MemoriesScaleTests`). Datos sintéticos con fechas entre 2012 y 2026, un 75 % con GPS.

| Elementos | Generar candidatos | Ordenar y deduplicar |
|---|---|---|
| 10 000 | 104 ms (248 candidatos) | < 1 ms (13 mostrados) |
| 100 000 | 751 ms (3 479 candidatos) | 5 ms (17 mostrados) |

No incluye la lectura del catálogo ni la carga de portadas, y no es una medida de la página en Windows.

## Importación (medido en Linux; Windows 11 pendiente)

Banco reproducible: `tools/import-bench` (genera un conjunto sintético sin datos personales e importa con el `ImportService` real; informe JSON con fases, MB/s, archivos/s, CPU, memoria y verificación SHA-256). Informes en [`artifacts/perf/2026-11-11-import-linux`](../artifacts/perf/2026-11-11-import-linux/).

```
dotnet run -c Release --project tools/import-bench -- generate --out D:\pwbench\A --photos 3000 --photo-kb 1200 --videos 6 --video-mb 150 --dup-pct 25 --sidecar-pct 5 --live-pct 5
dotnet run -c Release --project tools/import-bench -- run --data D:\pwbench\A --work D:\pwbench\work --workers 2 --mode copy --background --drain --verify
```

**Entorno:** contenedor Linux, 4 vCPU Intel Xeon 2,1 GHz, 15 GB de RAM, disco virtual con caché de páginas caliente (no modela un HDD, un USB ni Defender). Release, .NET 10.

**Conjunto A:** 3 269 archivos, 5,4 GB. Contiene 3 000 JPEG de 2560×1920 (25 % duplicados exactos), 150 XMP, 125 clips Live Photo de 3 MB y 6 vídeos de 150 MB.

| Medida (A, copiar a la biblioteca, 2 workers) | Antes (`855c8e5`) | Después |
|---|---|---|
| Primer aviso de progreso | al terminar el escaneo | 0,003 s (fase «Buscando…») |
| Avisos de progreso enviados a la UI | 6 014 (2 por archivo) | 73 (≤ 5/s) |
| Primer elemento en la cuadrícula | al terminar toda la importación | 2 s después del primer elemento importado (refresco progresivo) |
| Importación (copia + SHA-256 + catálogo) | 15,8 s · 340 MiB/s | 14,7 s · 366 MiB/s |
| Miniaturas y hash perceptual tras importar | **271,7 s** | **64,3 s** |
| Miniaturas compitiendo con la importación | sí (137 durante la importación) | no: esperan a que termine; la cuadrícula sigue pidiendo las visibles |
| Memoria máxima | 404 MiB | 261 MiB |
| SHA-256 de cada copia frente al catálogo | 2 484/2 484 correctos | 2 484/2 484 correctos |

Causas encontradas, por orden de impacto:

1. **La interfaz no mostraba nada durante la importación.** La cuadrícula solo se recargaba con `ImportFinished`, y durante el escaneo no se emitía ningún progreso: la barra decía «Iniciando…» hasta tener la lista completa. Ahora el escaneo informa de los archivos examinados, los compatibles y la carpeta actual (solo el nombre). La cuadrícula se refresca a intervalos crecientes (de 2 s a 15 s) mientras tiene menos de 2 000 elementos y no hay selección.
2. **Las miniaturas decodificaban la foto completa.** Para 360 px, el escalado de JPEG a 1/8 se quedaba por debajo del objetivo y el código volvía al tamaño completo, en lugar de usar 2/8. Afecta a todos los JPEG del usuario: en Windows también se decodifican con Skia. HEIC y RAW pasan por WIC, que ya escalaba.
3. **La pasada de miniaturas era secuencial** (un núcleo) y **el hash perceptual volvía a decodificar el original**. Ahora la pasada usa todos los workers de fondo, y el hash se calcula desde la miniatura sin ediciones.
4. **Cada archivo encolaba dos avisos en el hilo de UI**, y cada aviso hacía dos saltos de despachador. Ahora los avisos están limitados a 5 por segundo en el servicio, y en la UI hay como máximo un despacho pendiente con el último valor.

**Workers (A, con miniaturas al final):**

| Workers | Importación | MiB/s | Archivos/s | CPU media | Miniaturas después |
|---|---|---|---|---|---|
| 1 | 24,1 s | 223 | 136 | 25 % | 128,9 s |
| 2 (por defecto con 4 núcleos) | 14,5 s | 370 | 225 | 48 % | 64,1 s |
| 4 | 10,6 s | 506 | 308 | 86 % | 34,1 s |
| 6 | 10,3 s | 524 | 319 | 85 % | 33,9 s |
| 8 | 10,0 s | 539 | 328 | 84 % | 32,0 s |

El rendimiento escala hasta el número de núcleos y después se estanca. No se cambia el valor por defecto (la mitad de los núcleos, entre 1 y 4), porque deja CPU libre para la interfaz. Con caché caliente, SHA-256 es el coste dominante. En un HDD o un USB el límite será el disco; hay que medirlo en Windows.

**Conjunto B:** 50 000 JPEG pequeños (2,2 GB, 25 % duplicados), 2 workers. La importación tarda 93,3 s (536 archivos/s), con 40 % de CPU media y 265 MiB de memoria máxima. El primer progreso llega a los 0,003 s y el primer elemento importado a los 1,3 s. Tiempo de worker sumado por fase:

| Fase | Tiempo |
|---|---|
| Copia + SHA-256 | 67,5 s |
| Inserción en el catálogo | 64,7 s |
| Estado de cada elemento | 22,9 s |
| Búsqueda de duplicados | 9,1 s |
| Metadatos | 6,6 s |
| Firma | 3,6 s |
| Escaneo | 0,14 s |

**Siguiente optimización medida, no hecha:** agrupar en lotes las escrituras en SQLite (inserción de recursos y estado de elementos). Con archivos pequeños suponen casi la mitad del tiempo.

## Visor tras una importación grande (Linux medido; Windows 11 pendiente)

Banco `tools/import-bench viewer` sobre 8.685 JPEG sintéticos (9 GB) añadidos sin mover, con 2 workers. La pasada de fondo de miniaturas y hashes lleva 10 s en marcha. Se abren 100 fotos: la 1, la 529, la 8.685 y 97 al azar. Se mide el tiempo hasta tener la vista previa de 2048 px. Informes en [`artifacts/perf/2026-11-11-viewer-linux`](../artifacts/perf/2026-11-11-viewer-linux/).

| | p50 | p95 | máx. | Sin terminar |
|---|---|---|---|---|
| Antes (`aa2cfac`) | 314 ms | 373 ms | 396 ms | 0 |
| Después | 303 ms | 345 ms | 367 ms | 0 |

Con decodificadores que terminan, la cola de fondo apenas retrasa al visor: el semáforo atiende por turnos. El negro infinito aparece cuando un trabajo de fondo **no termina**, por ejemplo la extracción nativa de fotogramas de un vídeo. Ese caso lo reproduce `ViewerPriorityTests`: antes la vista previa no llegaba nunca; ahora llega en menos de 1 s. Ver [ADR-0015](decisions/0015-thumbnail-lanes.md).

Además, el visor muestra primero la miniatura pequeña de la caché, sin generar nada, y carga el inspector después de la primera imagen.

## Incidencia HEIC del 14-11-2026: visor negro y CPU alta ([ADR-0016](decisions/0016-thumbnail-generation-ownership.md))

**Reproducción (Linux, decodificador real con 100 ms extra por decodificación para emular un códec caro):** `GridScrollStarvationTests`.

| Tras 199 miniaturas pedidas y abandonadas por la cuadrícula | `2c0bf51` (antes) | Después |
|---|---|---|
| Espera de la vista previa del visor | **11,1 s** (crece con lo que se desplaza) | < 1 s |
| Decodificaciones ejecutadas | 199 + 1 | ≤ 6 |

**Prueba de 30 minutos** (`tools/import-bench soak`, Linux, 4 vCPU). Biblioteca de 8.685 JPEG sintéticos (9 GB) con la pasada de fondo activa. Cada 0,5 s la cuadrícula pide y abandona 30 miniaturas, y el visor abre otra foto abandonando la anterior. Informe en [`artifacts/perf/2026-11-14-viewer-soak-linux`](../artifacts/perf/2026-11-14-viewer-soak-linux/); medido sobre `7b36f18`, con el mismo `ThumbnailService` que la versión final.

| Aperturas | Fallos | p50 | p95 | p99 | Máx. |
|---|---|---|---|---|---|
| 2.102 | 0 | 379 ms | 488 ms | 558 ms | 1.135 ms |

| Minuto | Conjunto de trabajo | Heap administrado | Hilos | Descriptores | Decodificaciones vivas |
|---|---|---|---|---|---|
| 0 | 146 MiB | 19 MiB | 15 | 128 | 0 |
| 4 | 211 MiB | 1 MiB | 16 | 136 | 0 |
| 14 | 227 MiB | 10 MiB | 16 | 136 | 0 |
| 24 | 255 MiB | 8 MiB | 15 | 136 | 0 |
| 30 | 269 MiB | 4 MiB | 16 | 136 | 0 |

Hilos, descriptores y decodificaciones vivas se mantienen planos. El conjunto de trabajo nativo sube despacio (+58 MiB en 26 min) con el heap administrado estable. No está explicado (memoria nativa de Skia o caché de archivos) y queda como punto a vigilar en la prueba larga en Windows.

**WIC/HEIC en el runner de Windows** (`.github/workflows/heic-bench.yml`, fixtures HEIC sintéticos de 12, 24 y 48 MP generados con `tools/heic-bench/make_fixtures.py`):
- Se instaló «HEIF Image Extension» 1.2.65.0 y WIC muestra «Microsoft HEIF Decoder».
- `GetFileFromPathAsync`, `OpenAsync` y `BitmapDecoder.CreateAsync` tardan unos 1–3 ms en caliente (~120 ms la primera vez).
- `GetPixelDataAsync` **falla siempre con `0xC00D5212`** (MF_E_TOPO_CODEC_NOT_FOUND): no hay decodificador HEVC. El paquete gratuito «HEVC Video Extensions from Device Manufacturer» no está disponible para `winget` en el runner, y el de la Store es de pago.
- **Conclusión:** en GitHub Actions no se pueden medir tiempos de decodificación HEIC; hacen falta un Windows 11 con HEVC. En un equipo sin HEVC, todos los HEIC fallan al instante, no se cuelgan. La app ahora lo explica con un mensaje propio en lugar de pedir la extensión HEIF.

**Pendiente en Windows 11 con una biblioteca real (QA #43–45):** tiempos por fase de HEIC de 12, 24 y 48 MP (p50, p95 y máximo), CPU y memoria durante 30–60 min, y versión de los códecs. El registro del visor y `tools/diagnostics/Collect-PhotosWindowsPerformance.ps1` recogen estos datos sin rutas.

## Pendiente de medir
- Importación de fotos reales (copiar y sin mover) en HDD y USB: las medidas son con un SSD.
- HEIC y RAW reales de 24 y 48 MP: el tiempo lo ponen los códecs de Windows.
- Un PC con pocos núcleos o sin tarjeta gráfica.
