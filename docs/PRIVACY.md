# Privacidad

**Photos Windows no envía nada a Internet.** No hay cuentas, telemetría, analítica, sincronización en la nube ni servicios de IA remotos. No hay integración con iCloud ni con ningún servicio de Apple.

| Dato | Dónde se guarda | Sale del equipo |
|---|---|---|
| Fotos y vídeos originales | Donde estaban (Añadir sin mover) o en `originals/` de la biblioteca | No |
| Catálogo (metadatos, álbumes, palabras clave, recetas de edición) | `catalog.db` en la carpeta de la biblioteca | No |
| Miniaturas | `cache/` (reubicable y borrable) | No |
| Ajustes de la app y bibliotecas recientes | `%LOCALAPPDATA%\PhotosWindows\settings.json` | No |
| Registros de diagnóstico | `%LOCALAPPDATA%\PhotosWindows\logs` (7 días) | No (el usuario puede abrirlos y compartirlos manualmente) |
| Tiempos por fase de cada importación | Mismo registro local, una línea al terminar | No. Solo duraciones y recuentos: sin rutas ni nombres de archivo |
| Tiempos de cada apertura en el visor y estado de las colas de miniaturas | Mismo registro local | No. Identificador interno, formato, tamaño en bytes y píxeles, duraciones y recuentos; sin rutas ni nombres |
| Informe de rendimiento (`tools/diagnostics/Collect-PhotosWindowsPerformance.ps1`) | ZIP en el Escritorio, solo si el usuario lo confirma tras ver el resumen | No se envía nunca automáticamente. Reemplaza rutas y nombres de archivo; no incluye fotos, miniaturas, GPS, personas ni rostros |
| Coordenadas GPS | Catálogo | No. Al exportar, la ubicación **no** se incluye salvo que el usuario lo active |
| Personas: rostros (posición), descriptores numéricos (128 valores por rostro), grupos y nombres | Catálogo (`faces`, `people`, `face_analysis`) | No. Fuera de las copias de seguridad salvo que el usuario lo marque |
| Miniaturas de rostros | `cache/faces/` de la biblioteca | No |
| Modelos de rostros (YuNet, SFace) | `%LOCALAPPDATA%\PhotosWindows\models` | Se **descargan** solo si el usuario lo pide (ver abajo) |

## Funciones inteligentes
Todas locales y opt-in.
- **Fotos similares:** hash perceptual (dHash); no identifica personas ni contenido.
- **Personas** ([ADR-0010](decisions/0010-people-local-face-grouping.md)): desactivada hasta que el usuario la activa en una biblioteca tras un diálogo que explica qué se procesa, qué se guarda y cómo borrarlo. Detecta rostros y agrupa los parecidos **en el equipo**. Los grupos son sugerencias: los nombres solo los escribe el usuario; la app nunca deduce quién es alguien, no consulta contactos, redes ni servicios, y no infiere atributos (edad, sexo, origen, emociones…). Se puede excluir cualquier foto, corregir o borrar grupos y **borrar todos los datos de reconocimiento facial** (Ajustes › Personas), que se eliminan físicamente del catálogo (`secure_delete`, WAL vaciado, `VACUUM`) junto con las miniaturas de rostros.
- **Descarga de modelos:** la única conexión de red de la app. La inicia el usuario tras ver proveedor (réplica oficial de OpenCV Model Zoo en Hugging Face), tamaño y licencias. Es una petición HTTP GET de dos archivos con un agente genérico; no se envía ninguna foto, rostro, nombre, identificador ni dato de la biblioteca. Los archivos se comprueban con SHA-256 y después todo funciona sin conexión. También se pueden instalar desde archivos sin red.

## Lugares
- El mapa se dibuja con datos incluidos en la aplicación (Natural Earth, dominio público). **No se descargan teselas** ni se hace ninguna petición de red al abrir, mover o ampliar el mapa.
- **No hay geocodificación** (ni directa ni inversa): las coordenadas nunca salen del equipo y las zonas se muestran como coordenadas aproximadas, no como direcciones.
- Los filtros de Lugares y la preferencia de mapa se guardan en la configuración local del usuario; esa configuración no contiene coordenadas.
- «Quitar ubicación» solo modifica el catálogo; los archivos originales no se tocan (verificado por SHA-256 en las pruebas de UI).

## Recuerdos
- Se calculan en el equipo con reglas fijas ([`MEMORIES.md`](MEMORIES.md)) a partir del catálogo: fechas, coordenadas y marcas de favorita/editada. **No hay ninguna petición de red**, ni geocodificación, ni análisis del contenido de las fotos.
- Las coordenadas se muestran aproximadas («alrededor de 38,72° N, 9,14° W»); nunca se convierten en una dirección ni en un nombre de lugar.
- La «zona habitual» que se usa para detectar viajes se calcula al vuelo y **no se guarda ni se muestra**.
- Recuerdos solo usa Personas si la activaste en esa biblioteca, y solo los grupos a los que pusiste nombre. No activa Personas ni analiza rostros.
- Lo único que se guarda son tus decisiones (recuerdos ocultos y exclusiones) en el catálogo de la biblioteca.

## Dispositivos (iPhone por USB)
- La app lee el teléfono a través de Windows (WPD) solo mientras está en la página «Dispositivos». No usa cuentas de Apple, iCloud ni red, y no guarda códigos, registros de confianza ni identificadores del teléfono.
- «Explorar» no copia nada: las miniaturas y vistas previas se leen en memoria.
- Al importar, los archivos pasan por tandas por una carpeta temporal que se borra al terminar: `%LOCALAPPDATA%\PhotosWindows\device-staging` si la biblioteca está en el mismo disco, o una carpeta oculta junto a la biblioteca si está en otro.
- Borrar del teléfono está desactivado mientras no se haya verificado con un iPhone real; cuando se active, solo borrará elementos con copia verificada y tras confirmación expresa.
## Copia de originales
- Se escribe solo en la carpeta que elijas; no hay red. El manifiesto no incluye rutas de tu equipo, coordenadas GPS, personas ni datos faciales (los archivos copiados conservan, como es lógico, sus propios metadatos).
- El destino y el historial de las últimas copias se guardan en la configuración local de este equipo.

## Registros
Los logs registran qué falló y dónde en el programa, nunca rutas ni nombres de archivo, biblioteca o álbum: se sustituyen por un código corto que cambia cada vez que se abre la app (`<a1b2c3.jpg>`), también dentro de los mensajes de error de Windows. No contienen imágenes ni metadatos personales. No se incluyen miniaturas en ningún informe. El análisis de Personas solo registra recuentos y el tipo de error: nunca rostros, posiciones, descriptores ni nombres.
