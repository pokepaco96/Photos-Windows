# Changelog

Formato basado en [Keep a Changelog](https://keepachangelog.com/es-ES/1.1.0/); versionado semántico.

## [Unreleased]

## [0.3.1] - 2026-12-27
### Fixed
- Al copiar a la biblioteca muchas fotos con el mismo nombre, como las de varias carpetas de una tarjeta, muy de vez en cuando una se quedaba sin importar.

## [0.3.0] - 2026-12-26
Versión dedicada a la velocidad y a que no se pierda ni se bloquee nada. Cifras y método en `docs/PERFORMANCE.md`.
### Added
- **Deshacer** con Ctrl+Z, o con el botón del aviso, al marcar favoritos, ocultar, eliminar, quitar de un álbum o reordenar.
- **Seleccionar un día, mes o año** pulsando su cabecera; con Ctrl se añade o se quita. Con el teclado, Ctrl+Mayús+A.
- **Ir a una fecha** con la barra de años y meses, y **sugerencias** al buscar: álbumes, palabras clave, años, personas y cámaras.
- **Corregir la fecha** de una o varias fotos, también sumando o restando horas. **Palabras clave**: renombrar, unir y borrar.
- **Ediciones anteriores** de una foto, con lo que cambió cada una, para recuperarlas.
- **Ver al 100 %** en el visor (tecla Z), con los píxeles reales también en fotos de 48 MP.
- Selección arrastrando el ratón en Dispositivos, con la cuenta al momento.
- La ventana recuerda su tamaño y su sitio. En Ajustes se eligen el orden de la fototeca, los segundos del pase de diapositivas y cuánto trabaja en segundo plano.
- «Actualizar» las fotos que otro programa ha cambiado. Los álbumes inteligentes muestran su portada y cuántas fotos tienen.
- Comprobar y restaurar copias, y buscar archivos movidos, muestran el progreso y se pueden cancelar. Una copia de biblioteca cortada continúa donde estaba.
### Changed
- **Importar 4.000 fotos** tarda un segundo en vez de 2,6. Del móvil se importa por lotes: ya no hace falta el doble de espacio libre.
- **Abrir una foto** de 12 MP sin caché: 32 ms en vez de 140. La siguiente, ya preparada, sale al instante.
- **Editor**: al mover un control, la foto cambia en 22 ms en vez de 107, y también mientras se arrastra. La vista previa usa la tarjeta gráfica si la hay. El valor de cada ajuste se ve siempre junto a su nombre.
- **Exportar** 40 fotos editadas: 1,8 s en vez de 10,4. **Miniaturas**: unas 700 por segundo con el PC libre en vez de 250, y ceden en cuanto se usa la app.
- **Bibliotecas grandes**: seleccionar todo, cambiar la agrupación o volver a una sección con 50.000 o 100.000 fotos ya no congela la ventana.
- La app arranca antes, sobre todo la primera vez, usa menos memoria y no gasta procesador mientras no se usa.
- Todo se puede hacer con el teclado, y los lectores de pantalla anuncian la selección, los cambios y el final de las tareas, también en español.
- Los mensajes de error dicen la causa y qué hacer, en el idioma de la app. Los registros ya no contienen rutas ni nombres de archivo.
### Fixed
- **Colores apagados** en fotos con perfil Display P3, Adobe RGB o ProPhoto, y en las miniaturas HEIC. Las miniaturas guardadas se rehacen solas.
- **La app se cerraba** al reproducir vídeos con Narrador u otra herramienta de accesibilidad abierta.
- **Abrir la app dos veces** interrumpía la importación de la primera: ahora se enseña la ventana que ya estaba.
- Se avisa antes de empezar si no hay espacio para importar, exportar o copiar, y un disco que se llena a la mitad no deja nada a medias.
- Vídeos sin miniatura, porque Windows no contestaba o estaba ocupado; fotos de un disco desconectado que mantenían el trabajo de fondo en marcha sin fin.
- Una importación podía quedarse esperando para siempre con una foto dañada y su RAW del mismo tamaño.
- De dos fotos idénticas en una tarjeta o en una carpeta de red, a veces se conservaba «foto - copia» en vez de «foto».
- Una foto del teléfono que estaba en «Eliminados recientemente» se daba por guardada.
- Comprobar una copia o la biblioteca se detenía en el primer archivo que otro programa tuviera abierto. Los problemas de una copia desaparecían de la lista al terminar.
- Eliminar los datos de Personas no borraba los recortes de caras si alguno estaba en uso.
- Un error inesperado, o quedarse sin Internet al descargar los modelos, dejaba la barra de actividad ocupada hasta reiniciar.
- Con una fecha mal escrita en un álbum inteligente se perdía lo escrito.
- La última fila o columna de algunas fotos salía gris. Un recorte de forma fija la perdía en los bordes de la foto. En el visor, las flechas sobre las estrellas cambiaban de foto.
- Al borrar, el foco del teclado pasa a la foto siguiente en vez de perderse.
- **Girar una foto reflejada** la giraba hacia el lado contrario. Un recorte de 4:3 girado seguía llamándose 4:3 y cambiaba de forma al tocarlo.
- Con el uso, la app se quedaba con memoria: al mover un control, al abrir el menú de importar y, a veces, al salir de un vídeo. Ahora la devuelve.
- Las fotos con transparencia salían con los bordes y las sombras más oscuros.
- Con la caché en un disco desconectado, la biblioteca no se abría: ahora usa la suya hasta que vuelva.
- En un pase de diapositivas de un segundo por foto, las que tardaban más en abrirse no llegaban a verse.
- El álbum elegido en Lugares se confundía con otro al cambiar de biblioteca. En el mapa, acercarse a una zona nada más abrirla a veces no hacía nada.
- En una ventana pequeña no cabían las fotos y se cortaban textos y botones: ahora el panel lateral se encoge a iconos, los botones siguen en otra línea y la ventana tiene un tamaño mínimo.
- En un álbum inteligente no se veía el botón de quitar una regla.
- En una ventana pequeña, al abrir una zona del mapa con el teclado se perdía el foco. Al abrir el editor, el foco se iba a «Atrás» y la barra espaciadora salía de él.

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
