# Guía de desarrollo

## Requisitos
- .NET SDK 10 (ver [`global.json`](../global.json)).
- Para la app: Windows 11 y Visual Studio con la carga de trabajo «Desarrollo de aplicaciones de Windows» (Windows App SDK).

## Compilar y probar
```bash
# Núcleo y pruebas (Windows, Linux o macOS)
dotnet test PhotosWindows.Core.slnf -c Release

# Aplicación (solo Windows)
dotnet build src/PhotosWindows.App/PhotosWindows.App.csproj -c Release -p:Platform=x64

# Carpeta autocontenida, como la que se publica
dotnet publish src/PhotosWindows.App/PhotosWindows.App.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained true -o artifacts/PhotosWindows-win-x64

# Rendimiento del catálogo
dotnet test PhotosWindows.Core.slnf --filter Category=Performance

# Interfaz: usa la app publicada en artifacts/PhotosWindows-win-x64
dotnet test tests/PhotosWindows.UIAutomation.Tests -c Release
```

Las pruebas de interfaz mueven el ratón y escriben: no uses el equipo mientras se ejecutan. En GitHub se lanzan a mano con el workflow *UI automation (Windows)*. Más en [pruebas de interfaz](QA_AUTOMATION.md).

Para ejecutar la app sin tocar tus ajustes ni tus bibliotecas recientes, pon en `PHOTOSWINDOWS_DATA_DIR` una carpeta vacía.

## Estructura
| Carpeta | Contenido |
|---|---|
| `src/PhotosWindows.Domain` | Entidades y reglas, sin dependencias |
| `src/PhotosWindows.Application` | Casos de uso y puertos |
| `src/PhotosWindows.Infrastructure` | SQLite, metadatos, ajustes y registros |
| `src/PhotosWindows.Imaging` | Decodificación, edición y codificación (SkiaSharp) |
| `src/PhotosWindows.MachineLearning` | Detección y comparación de rostros (ONNX Runtime) |
| `src/PhotosWindows.Platform.Windows` | WIC (HEIF, AVIF, TIFF, RAW), vídeo y dispositivos USB |
| `src/PhotosWindows.App` | Aplicación WinUI 3 (MVVM) |
| `tests/` | Pruebas unitarias, de integración y de interfaz |
| `tools/` | Medidas de rendimiento, diagnóstico y preparación del mapa |
| `artifacts/qa` y `artifacts/perf` | Evidencias de algunas ejecuciones |

Las dependencias van siempre hacia dentro: ver [arquitectura](ARCHITECTURE.md).

## Contribuir
- **Los originales no se tocan.** Ningún cambio puede modificar, mover ni borrar una foto del usuario sin que lo pida ([ADR-0006](decisions/0006-deletion-lifecycle.md)).
- **Nada sale del equipo.** Sin telemetría ni peticiones de red nuevas.
- **Solo datos sintéticos** en pruebas, capturas e incidencias: ni fotos propias, ni nombres, ni rutas, ni coordenadas reales.
- Un fallo se arregla con una prueba que lo reproduzca. Las pruebas no se borran ni se relajan para que pasen.
- Los textos de la interfaz van en español e inglés.
- Una decisión importante lleva su [ADR](decisions/README.md), y un cambio visible, su línea en el [historial](../CHANGELOG.md).
