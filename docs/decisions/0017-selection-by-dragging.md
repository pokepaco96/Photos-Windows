# ADR-0017 · Selección arrastrando un rectángulo

**Contexto.** Seleccionar muchas fotos exigía Ctrl o Mayús y un clic por foto. Se pide lo mismo que en el Explorador de archivos: arrastrar desde un hueco, o desde una foto, y que quede seleccionado lo que toca el rectángulo. La cuadrícula puede tener 100 000 fotos y solo existen los mosaicos cercanos a la pantalla (`ItemsWrapGrid` virtualiza).

**Decisión.**

- **Lo que toca el rectángulo se calcula, no se busca.** `TileGridLayout` (en `Domain`, sin nada de WinUI) sabe el tamaño del mosaico, el de los encabezados y cuántas fotos tiene cada día, y convierte un rectángulo en rangos de posiciones. Así vale igual lo que está fuera de la pantalla, y se prueba sin abrir la app.
- **La selección se guarda en rangos** (`IndexRange`), como hace el propio `GridView` con `SelectRange` / `DeselectRange`. Con una lista de fotos, seleccionar *n* costaba *n²*: Ctrl+A con 50 000 fotos tardaba 18 s.
- **Una vez por fotograma, y solo lo que ha cambiado.** Los eventos del ratón guardan la posición; en `CompositionTarget.Rendering` se compara con el rectángulo anterior.
- **Mayús añade, Ctrl invierte, Esc devuelve la selección que había**, y la cuadrícula se desplaza sola al acercarse al borde, más deprisa cuanto más lejos.
- **Solo con el ratón.** El dedo y el lápiz siguen desplazando. En un álbum manual, arrastrar una foto la mueve de sitio, y el rectángulo empieza en un hueco.
- **La fuente de la cuadrícula por días guarda su propia selección** (`PhotoGridSource`, con `ISelectionInfo`). Los álbumes manuales nunca usan esa fuente: una cuadrícula que la ha tenido sigue preguntándole a ella, y al arrastrar dos fotos del álbum se movía solo una.

**Alternativas.**
- *Mirar qué mosaicos hay bajo el rectángulo* (`FindElementsInHostCoordinates`): no ve lo que ya ha salido de la pantalla y cuesta más cuantas más fotos se ven.
- *Un control de cuadrícula propio*: habría que rehacer el teclado, la accesibilidad y el arrastre entre álbumes.

**Consecuencias.** `TileGridLayout` tiene que conocer los márgenes de los mosaicos y encabezados de la plantilla: si cambia la plantilla, cambia ahí. Los escenarios S81 y S96 comparan cada mosaico visible con el rectángulo dibujado.
