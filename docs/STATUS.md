# Estado y próximos pasos

Versión actual: **0.3.1** (27 de diciembre de 2026). Lo que cambió en cada una está en el [historial](../CHANGELOG.md).

## Qué funciona
| Área | Cómo está comprobada |
|---|---|
| Biblioteca, importación, búsqueda, organización, edición, exportación y copias | Pruebas automáticas en Linux y Windows, y escenarios que usan la interfaz |
| Lugares y Recuerdos | Igual, con fotos sintéticas |
| Personas | Pruebas con los modelos reales y retratos de dominio público. Los escenarios de interfaz necesitan descargar los modelos: no se repitieron para la 0.3.0 ni la 0.3.1 |
| iPhone por USB | Solo con un dispositivo simulado. Borrar del teléfono está desactivado |
| Rendimiento | Medido en Windows 11 con bibliotecas sintéticas de hasta 100.000 fotos ([cifras](PERFORMANCE.md)) |

## Qué falta por comprobar
La [lista de comprobación manual](QA_CHECKLIST.md) todavía no se ha completado en un Windows 11 limpio. En concreto:

- HEIC, AVIF, RAW y vídeo reales de cámaras y teléfonos. Un visor en negro con una biblioteca grande que tenía un HEIC (noviembre de 2026) se corrigió con reproducciones sintéticas ([ADR-0015](decisions/0015-thumbnail-lanes.md), [ADR-0016](decisions/0016-thumbnail-generation-ownership.md)), sin repetirlo con archivos reales.
- Un iPhone real, y un disco externo que se desconecta a mitad de una copia.
- Narrador, contraste alto y pantalla al 150 y al 200 %.

## Qué falta para una versión 1.0
| Paso | Notas |
|---|---|
| Firma del programa | Sin ella, SmartScreen avisa al abrirlo. El 27 de diciembre de 2026 Windows Defender borró además el ZIP de la 0.3.0 al descargarlo (`Wacatac.H!ml`, un modelo automático). Al repetir la descarga ese mismo día no saltó, y su análisis del contenido no encuentra amenazas. Hace falta un certificado, o publicar en Microsoft Store |
| Instalador (MSIX) | Hoy es una carpeta autocontenida ([ADR-0009](decisions/0009-packaging.md)). Al hacerlo hay que comprobar que bibliotecas, copias y modelos siguen en rutas visibles, que desinstalar no los borra, y que el acceso a dispositivos USB funciona |
| Modelos de rostros | Revisión jurídica antes de cualquier uso comercial ([revisión](research/FACE_MODELS_REVIEW.md)) |

## Ideas para después
- Windows App SDK 2.x ([ADR-0002](decisions/0002-windows-app-sdk-version.md)).
- Editor: curvas, niveles, reducción de ruido, máscaras y 16 bits.
- RAW avanzado con LibRaw, según su licencia y tamaño.
- Mapas detallados instalados por el usuario, si hay una fuente que permita usarlos sin conexión.
- Windows en ARM64.

No está previsto: agrupar mascotas, sincronizar con la nube ni añadir cuentas.
