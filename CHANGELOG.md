# Changelog

Formato basado en [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/); versionado semántico.

## [Unreleased]

## [0.2.0] - 2026-12-24
### Added
- **Selección arrastrando el ratón** en la fototeca, los álbumes y Dispositivos, como en el Explorador: Mayús añade, Ctrl invierte, Esc cancela y la cuadrícula se desplaza sola al llegar al borde. Un clic en una zona vacía quita la selección.
- El visor prepara la foto siguiente mientras miras la actual.
- El clip de una Live Photo vuelve a la foto al terminar.
### Changed
- Marcar favoritos, ocultar, borrar o editar ya no reconstruye la cuadrícula: se mantienen la posición, la selección y las miniaturas.
- Las consultas del catálogo ya no se ejecutan en el hilo de la interfaz.
- Importación, limpieza de la caché, verificación, duplicados, vaciado de la papelera, editor y exportación más rápidos (cifras en `docs/PERFORMANCE.md`).
- La copia de seguridad guarda la suma SHA-256 leída del original, no la de la copia, así que detecta una copia dañada; además lee cada original una vez menos.
### Fixed
- **Importar copiando perdía fotos con el mismo nombre** (IMG_0001.JPG en varias carpetas): se daban por fallidas y podían borrar la copia ya terminada de otra.
- **Abrir otra biblioteca durante una importación** hacía que las fotos siguientes se registraran en ella. Lo mismo podía mezclar miniaturas de dos bibliotecas.
- Un solo archivo con un error inesperado detenía toda la importación.
- Si fallaba la primera de dos copias idénticas, la segunda se descartaba como duplicada y la foto se perdía.
- Si fallaba la restauración del catálogo, la biblioteca quedaba cerrada.
- Tras mover la caché no se volvían a crear las miniaturas. Una miniatura vacía o dañada dejaba su hueco en blanco para siempre.
- En el visor, guardar los datos justo después de cambiar de foto escribía los de la anterior. «Siguiente» se desactivaba mientras cargaba. Al volver del editor se mostraba la primera foto abierta, no la editada.
- En un álbum, mover varias fotos a la vez perdía movimientos, y con un filtro puesto las colocaba en otro sitio.
- Las fotos exportadas o editadas a tamaño completo se suavizaban ligeramente.
- Al reducir el zoom en el visor, a veces los lectores de pantalla seguían anunciándolo como desplazable.
- Si la última biblioteca no se podía abrir por un error de disco, la ventana quedaba vacía sin explicación.

## [0.1.0] - 2026-12-19
### Added
- **Personas** (opt-in, local): detección de rostros (YuNet) y descriptores (SFace) con ONNX Runtime en CPU; modelos descargados solo si el usuario lo pide, con SHA-256 verificado, o instalados desde archivos; consentimiento por biblioteca; agrupación determinista con nombres solo del usuario; nombrar, fusionar, separar («No es esta persona»), ignorar, portada, borrar persona, excluir fotos; reanálisis que conserva nombres al cambiar de modelo; sección en la barra lateral solo cuando funciona; información de personas en el visor; borrado físico de todos los datos faciales; copias sin datos faciales salvo que se elijan.
- Migración de catálogo v2 (aditiva) con prueba desde v1.
- Núcleo de biblioteca: catálogo SQLite con migraciones, FTS5 y copias previas a migración.
- Importación «Añadir sin mover» y «Copiar a la biblioteca» con SHA-256, duplicados, RAW+JPEG, clips de movimiento, sidecars XMP, cancelación y reanudación.
- Lectura de metadatos EXIF/IPTC/XMP/GPS/QuickTime.
- Miniaturas en caché con versión de edición; hash perceptual.
- Álbumes, carpetas, álbumes inteligentes, palabras clave, favoritos, ocultos, papelera y borrado definitivo con plan previo.
- Búsqueda local con filtros combinables.
- Edición no destructiva (geometría, luz, color, efectos, estilos) con deshacer/rehacer e historial.
- Exportación de originales y editados (JPEG/PNG/WebP) con metadatos limpios.
- Duplicados exactos y similares; copias de seguridad verificadas y restauración; verificación y reparación de biblioteca.
- Aplicación WinUI 3: bienvenida, fototeca agrupada y virtualizada, visor, editor, álbumes e inteligentes, duplicados, importaciones, ajustes; español e inglés.
- Capa Windows: decodificación WIC (HEIF/AVIF/TIFF/RAW con las extensiones de Microsoft Store) y fotogramas de vídeo.
- Pruebas de rendimiento del catálogo (10k/50k elementos).
- Suite de UI Automation (FlaUI/UIA3) que usa la app publicada a través de su interfaz: 28 escenarios, dataset sintético reproducible con SHA-256, perfil aislado (`PHOTOSWINDOWS_DATA_DIR`), capturas, árbol de accesibilidad y logs como evidencia; workflow *UI automation (Windows)*.
- Prueba de arranque del ejecutable publicado en CI.
- Identificadores y nombres accesibles en todos los controles, miniaturas y tarjetas de álbum.
- Miniaturas de vídeo mediante Media Foundation cuando Windows no ofrece miniatura del shell.
### Fixed
- La app publicada se cerraba al arrancar: `dotnet publish` no incluía `resources.pri` ni los `.xbf`.
- La ventana inicial podía ser mayor que la pantalla.
- La barra lateral resaltaba «Mis álbumes» estando en «Todas las fotos».
- La barra de actividad mostraba el progreso en lugar del resumen al terminar una importación, exportación o copia.
- Botones de la ventana casi invisibles con el tema oscuro de la app y Windows en claro.
- Valores cortados en las tarjetas de almacenamiento de Ajustes.
- Quitar una foto de un álbum la dejaba en pantalla y dejaba las miniaturas en blanco.
- Enter no abría la foto seleccionada; en el visor, las flechas y Escape no funcionaban según dónde estuviera el foco.
- En el visor la foto quedaba pegada arriba, o desbordaba tras «Siguiente».
- Lectores de pantalla: los detalles anunciaban la etiqueta sin el valor.
- Tooltip «Ctrl+Shift+I» al pasar el ratón por cualquier parte de la ventana.
- Plurales («1 photos»), recuento de las tarjetas de álbum y botón «Reset crop» cortado en el editor.
- Las copias de seguridad fallaban en Windows al renombrar la carpeta final porque una conexión SQLite agrupada mantenía abierto el catálogo copiado.
- La inferencia de zona horaria por GPS aceptaba cualquier diferencia.
