<div align="center">

<img src="src/PhotosWindows.App/Assets/AppIcon.png" width="96" alt="">

# Photos Windows

**Tus fotos y vídeos, ordenados en tu PC. Sin nube, sin cuentas y sin tocar los originales.**

[![CI](https://github.com/pokepaco96/Photos-Windows/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/pokepaco96/Photos-Windows/actions/workflows/ci.yml)
[![Última versión](https://img.shields.io/github/v/release/pokepaco96/Photos-Windows?label=versi%C3%B3n)](https://github.com/pokepaco96/Photos-Windows/releases/latest)
[![Licencia MIT](https://img.shields.io/badge/licencia-MIT-blue)](LICENSE)

[**Descargar para Windows**](https://github.com/pokepaco96/Photos-Windows/releases/latest) · [Guía de uso](docs/USER_GUIDE.md) · [Documentación](docs/README.md) · [English](README.en.md)

<img src="docs/images/library.webp" alt="La fototeca, con las fotos agrupadas por días">

</div>

## Qué hace

- **Ordena sin mover nada.** Indexa las fotos donde están o las copia a una carpeta tuya, por año y mes. Detecta duplicados y fotos parecidas.
- **Encuentra.** Busca por palabras, fecha, cámara o tipo. Álbumes, álbumes inteligentes por reglas, palabras clave y favoritos.
- **Edita sin destruir.** Recorte, luz, color y estilos. El archivo original no cambia nunca y siempre puedes volver a él.
- **Protege.** Copias comprobadas archivo a archivo, y otra copia de los originales en carpetas normales, que se abre sin la app.
- **Va rápido.** Indexa 4.000 fotos pequeñas en un segundo y abre una de 12 MP en 32 ms en un PC de gama media ([cómo se ha medido](docs/PERFORMANCE.md)).

<table>
  <tr>
    <td width="50%"><img src="docs/images/viewer.webp" alt="El visor con el panel de información"><br><b>Visor</b>: zoom hasta los píxeles de la foto, vídeo y todos los datos de la toma.</td>
    <td width="50%"><img src="docs/images/editor.webp" alt="El editor con los controles de luz y color"><br><b>Editor</b>: los cambios se ven al momento y se pueden deshacer.</td>
  </tr>
  <tr>
    <td><img src="docs/images/places.webp" alt="El mapa de Lugares con las fotos agrupadas por zona"><br><b>Lugares</b>: un mapa que funciona sin conexión.</td>
    <td><img src="docs/images/memories.webp" alt="Recuerdos sugeridos, cada uno con su explicación"><br><b>Recuerdos</b>: cada uno explica por qué aparece.</td>
  </tr>
</table>

También agrupa **Personas**, si tú lo activas: los rostros se analizan en tu PC y los nombres los pones tú. Está en español e inglés.

<sub>Las imágenes de las capturas son paisajes generados por ordenador.</sub>

## Instalar

1. Descarga el ZIP de la [última versión](https://github.com/pokepaco96/Photos-Windows/releases/latest).
2. Descomprímelo en una carpeta y abre `PhotosWindows.exe`. No necesita instalar nada más.
3. Crea una biblioteca y elige la carpeta de tus fotos.

Funciona en Windows 11 y en Windows 10 (1809 o posterior), de 64 bits. Para HEIC, AVIF y RAW hacen falta las extensiones de imagen de Microsoft Store: ver [formatos compatibles](docs/SUPPORTED_FORMATS.md).

> [!NOTE]
> El programa todavía no está firmado, así que Windows SmartScreen puede pedir confirmación al abrirlo. Cada versión publica el SHA-256 del ZIP para que puedas comprobarlo. Si tu antivirus bloquea la descarga, no lo desactives: [avísanos](https://github.com/pokepaco96/Photos-Windows/issues).

## Privacidad

No hay cuentas, telemetría ni sincronización. La app solo se conecta a Internet si tú le pides descargar los modelos de Personas (unos 39 MB), y no envía nada de tu biblioteca. [Qué guarda y dónde](docs/PRIVACY.md).

## Antes de confiarle tu colección

Es una versión 0.x. Tiene unas 860 pruebas automáticas y 88 escenarios que usan la app como una persona, pero siempre con datos sintéticos. Todavía falta:

- probarla a mano y de forma sistemática con archivos reales de muchas cámaras y móviles, con un iPhone conectado, con Narrador y con la pantalla al 150 y al 200 %;
- un instalador y la firma del programa.

Ten siempre otra copia de tus fotos. El detalle está en [estado y próximos pasos](docs/STATUS.md). Si algo falla, [cuéntalo aquí](https://github.com/pokepaco96/Photos-Windows/issues), sin adjuntar fotos ni datos personales.

## Desarrollo

C#, .NET 10 y WinUI 3. El núcleo se compila y se prueba en Windows, Linux o macOS:

```bash
dotnet test PhotosWindows.Core.slnf -c Release
```

Cómo compilar la app, la estructura y las pruebas: [guía de desarrollo](docs/DEVELOPMENT.md). Cómo está hecha y por qué: [arquitectura](docs/ARCHITECTURE.md) y [decisiones](docs/decisions/README.md).

## Licencia

[MIT](LICENSE): puedes usarlo, modificarlo y redistribuirlo conservando el aviso de copyright. Los componentes de terceros tienen [sus propias licencias](docs/THIRD_PARTY_NOTICES.md). Los derechos sobre los datos con que se entrenaron los modelos de Personas no están resueltos; por eso no se incluyen en la app ([revisión](docs/research/FACE_MODELS_REVIEW.md)).

«Photos Windows» es un nombre de trabajo. El proyecto no está afiliado a Apple ni a Microsoft.
