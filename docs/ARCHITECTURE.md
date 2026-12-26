# Arquitectura

```
┌──────────────────────── PhotosWindows.App (WinUI 3, MVVM) ────────────────────────┐
│ Views (XAML)  ←binding→  ViewModels (CommunityToolkit.Mvvm)  →  Application services │
└────────────────────────────────────────────┬───────────────────────────────────────┘
                                             │ DI (Microsoft.Extensions.DependencyInjection)
┌──────────────── PhotosWindows.Application (net10.0) ────────────────┐   ┌── PhotosWindows.Platform.Windows ──┐
│ LibraryManager · ImportService · ThumbnailService · Organization    │   │ WicRasterDecoder (HEIF/AVIF/TIFF/RAW)│
│ SearchService · EditingService/EditSession · ExportService          │◄──│ WindowsVideoFrameExtractor          │
│ DuplicateService · BackupService · LibraryMaintenanceService        │   └─────────────────────────────────────┘
│ Abstractions (ports): repositories, IImageRenderer, IRasterDecoder,  │
│ IMetadataReader, ICatalogStore, IClock, IFileDeleter, ISettingsStore │
└───────────────▲─────────────────────────────────────▲───────────────┘
                │                                     │
┌───────────────┴──── Infrastructure ────────┐  ┌─────┴────────── Imaging ─────────────┐
│ SQLite catalog (Dapper, FTS5, migrations)  │  │ SkiaImageRenderer (geometry 1 pass)  │
│ MetadataExtractorReader · JSON settings    │  │ ToneProcessor · PerceptualHasher     │
│ RollingFileLogger · FileDeleter (Recycle)  │  └──────────────────────────────────────┘
└────────────────────────────────────────────┘
                ▲
        PhotosWindows.Domain (entidades, reglas, sin dependencias)
```

## Reglas
- Dependencias hacia dentro: `Domain` ← `Application` ← (`Infrastructure`, `Imaging`, `Platform.Windows`) ← `App`.
- Las vistas no contienen lógica de negocio; el *code-behind* solo hace interacción visual (p. ej. arrastrar el recorte).
- Toda E/S y procesamiento pesado se ejecuta fuera del hilo de UI (`Task.Run` solo para trabajo de CPU: decodificar/renderizar).
- El trabajo de fondo usa todos los procesadores con el PC libre y cede en cuanto el usuario hace algo; `AppSettings.MaxBackgroundWorkers` lo limita si el usuario quiere. La memoria de las fotos decodificadas a la vez también tiene límite (`MemoryBudget`, `HeavyDecodeGate`).
- Un trabajo largo fija su biblioteca con `ILibraryContext.Pin` (ADR-0018), y todo lo que escribe en el catálogo pasa por una cola (ADR-0019).
- Una página solo muestra su última carga (`LatestLoad`), y ningún trabajo lanzado sin esperar pierde su error (`Unattended`).
- Cancelación con `CancellationToken` en importación, miniaturas, exportación, copias y verificación.
- Errores esperables (archivo corrupto, disco desconectado, permisos) se capturan por tipo y se informan; nunca `catch {}` silencioso. Los servicios dicen la causa (`UserError`, `BackupProblems`, `ImportMessages`), y la app pone el texto en el idioma del usuario; una prueba exige que exista en los dos.

## Flujos clave
**Importación** (`ImportService`): escaneo (omite ocultos/sistema, enlaces, caché y copias de la biblioteca) → trabajo persistido con un `import_item` por archivo → planificación por foto (`ImportPlanner`: primario + RAW + clip + XMP) → por unidad, en paralelo limitado: firma real, ¿ya catalogado?, SHA-256 (en modo copia se calcula mientras se copia a `*.pwpartial`), ¿duplicado?, metadatos, renombrado atómico sin sobrescribir, inserción transaccional (asset+archivos+palabras clave+FTS). Si la inserción falla se elimina la copia; si la app se cierra entre copia y catálogo, la verificación detecta la copia huérfana y permite adoptarla. Trabajos `Running` al abrir → `Interrupted` → reanudables.

**Render** (`SkiaImageRenderer`): decodificar (escalado si es posible) → matriz única (EXIF → giros → volteos → enderezado+zoom → recorte → escala) → `ToneProcessor` → codificar. La vista previa del editor hace los colores en la tarjeta gráfica cuando la hay (`GpuPreview`, ADR-0020); lo que se guarda, nunca. Las miniaturas pequeñas van juntas en `cache/thumbs/small.db`, una base de datos aparte del catálogo (un archivo por cada una frenaba un tercio la generación), y las grandes en `cache/thumbs/xx/<uid>_2048_v<versiónEdición>r<revisión>.jpg`: editar una foto solo invalida las suyas. Si esa base se daña o se borra, las miniaturas se vuelven a hacer.

**Edición**: `EditSession` mantiene la receta actual y el historial deshacer/rehacer (agrupando arrastres de un mismo control). La vista previa decodifica una vez a resolución de pantalla y solo re-aplica la receta. Guardar escribe la receta en `edit_recipes` y añade una entrada a `edit_history`; el original nunca se toca.

## Rendimiento
- La cuadrícula carga filas ligeras (`AssetSummary`, ~100 B) para toda la consulta; los mosaicos se crean cuando se ven y las miniaturas se cancelan al reciclarse. Al volver a una sección se enseña lo que ya había (`RecentGrids`) mientras no haya cambiado nada.
- Índices por fecha, tipo, visibilidad, favoritos, miniaturas pendientes, ubicación, cámara, hash.
- Decodificación JPEG escalada para miniaturas; caché en disco; dHash a 64 px.
- Medidas en `docs/PERFORMANCE.md`; `tools/perf-lab` compara dos versiones y una prueba en GitHub Actions falla si una operación empeora mucho.

## Registro
Logs locales en `%LOCALAPPDATA%\PhotosWindows\logs` (7 días, 10 MB/día). Sin rutas ni nombres de archivo: cada uno se sustituye por un código corto que se repite dentro del mismo registro (ver `PRIVACY.md`).
