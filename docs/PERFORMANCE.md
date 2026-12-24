# Rendimiento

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

## Pendiente de medir en Windows (QA manual)
- Páginas de Lugares y Recuerdos con 10k/50k/100k elementos reales (tiempo hasta el primer pintado, memoria).
- Importación de 1.000 JPEG reales (copiar y sin mover) en SSD y HDD.
- Generación de miniaturas por segundo con `MaxBackgroundWorkers` 1, 2 y 4.
- Desplazamiento de la cuadrícula con 50.000 elementos (fotogramas perdidos, memoria de trabajo).
- Apertura del visor (primer pintado desde miniatura grande y render a 3840 px).

## Rendimiento en Windows 11 (pendiente, manual)

**No medido.** Las cifras anteriores son de Linux o de Windows Server en CI con datos sintéticos. Procedimiento previsto para un equipo Windows 11 real, con bibliotecas de 10 000, 50 000 y 100 000 elementos:

1. Generar la biblioteca con archivos reales o duplicados de prueba. No usar fotos privadas en informes.
2. Medir el arranque en frío hasta el primer pintado de la cuadrícula, el desplazamiento rápido y la memoria (Administrador de tareas, conjunto de trabajo).
3. Medir el primer pintado de Lugares y Recuerdos, el tiempo de búsqueda y el análisis previo de la copia de originales.
4. Anotar el hardware (CPU, disco SSD/HDD, RAM) y la versión del commit.

Hasta que se haga, la fase 9 no pasa a `DONE`.
