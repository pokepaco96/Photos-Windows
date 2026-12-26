# ADR-0020 · La vista previa del editor, en la tarjeta gráfica; el resto, en C#

**Contexto.** Al mover un control del editor, la foto tardaba 107 ms en cambiar en pantalla, y mientras se arrastraba sin parar no cambiaba. Se ha comparado, para cada operación pesada, la mejor versión posible en C#, en Rust y en la tarjeta gráfica. La regla estaba puesta de antemano: otra tecnología entra solo si gana al menos un 20 % a la mejor versión en C#, de forma repetible y **sobre la operación completa**.

**Lo medido** (i5-12400F, RX 6700 XT, monitor de 75 Hz; medianas en ms, C# y Rust con el mismo algoritmo y el mismo resultado byte a byte):

| Operación completa | C# | Rust | Tarjeta gráfica | Decisión |
|---|---|---|---|---|
| Editor: de mover un control a verlo | 48–50 | ≈ 49 | **9** (22 en la app, contando la entrada y la página) | Tarjeta gráfica |
| — de eso, el cálculo de tono, 1600×1200 | 2,9–3,9 | 2,4–2,9 | 0,8 | |
| — y con nitidez | 3,2–4,3 | 2,8–3,6 | 1,2 | |
| Exportar una foto editada de 12 MP | 161,3 | 161,1 | no se usa | C# |
| — de eso, tono y nitidez de 12 MP | 14,9–16,7 | 12,4–12,8 | | |
| Redimensionar 2520 → 2048 | 1,0–1,1 | 1,0–1,2 | | C# |
| Redimensionar 4032 → 3840 | 3,6 | 6,2–6,5 | | C# |
| Miniatura de una foto de 12 MP, un hilo | 9,4 | 12,5 (`jpeg-decoder`), 31,6 (`zune-jpeg`) | | C# |

- **Rust no entra.** En el cálculo suelto del tono gana de un 11 a un 39 % según la ronda, pero ese cálculo es la vigésima parte de lo que se tarda en ver el cambio y la décima de una exportación: la operación completa se queda igual. En las miniaturas pierde, porque libjpeg-turbo (dentro de SkiaSharp) descodifica ya reducido. Una biblioteca nativa habría que compilarla, firmarla y mantenerla para nada.
- **Lo que se tarda está en la página**, no en el cálculo: un `WriteableBitmap` llega a la pantalla tres fotogramas después. Con C# y una superficie propia bajaba a 12,9 ms; con los sombreadores, a 9,1 (−30 %, igual en tres rondas de 350 muestras).

**Decisión** (`PhotosWindows.Imaging/Gpu`, `EditorScreen`).

- La forma (giros, recorte, enderezar) se hace en C# y se guarda; mientras solo cambian los colores, la foto ya está en la memoria de la tarjeta y dos sombreadores hacen el resto. Siguen paso a paso a `ToneProcessor`, y una prueba compara millones de valores.
- **Lo que se guarda y se exporta sale siempre de C#**: los mismos bytes en cualquier PC.
- Direct3D 11 se llama directamente. Win2D daba la misma velocidad y añadía 2,9 MB. Los sombreadores se compilan al entrar en el editor con el compilador que trae Windows.
- La imagen se presenta con la interfaz de Windows 11 (`IPresentationManager`), no con una cadena DXGI: es igual de rápida, y los programas que escriben sus cifras encima de los juegos (RivaTuner, por ejemplo) se enganchan a esas cadenas y las escribían encima de la foto.
- **Si algo falta, se usa C#**: Windows 10, un PC sin tarjeta gráfica, una foto con transparencia, un controlador que se reinicia a mitad o uno que calcula mal los colores (se comprueba con una imagen pequeña al empezar). La variable `PHOTOSWINDOWS_NO_GPU=1` obliga a ello.

**Alternativas.**
- *`CanvasImageSource` o una superficie del compositor*: pasan por la página y tardan lo mismo que ahora (43–48 ms).
- *Exportar también con la tarjeta gráfica*: el resultado dependería del PC, y casi todo el tiempo de una exportación es descodificar y codificar.

**Consecuencias.**
- Con el editor abierto, unos 40 MB más de memoria; al salir se devuelven (310 MB frente a 306 tras 40 entradas y salidas).
- Un control nuevo que cambie los colores hay que añadirlo en `ToneProcessor` y en `Tone.hlsl`; si falta en uno, falla `GpuPreviewTests`. Y hay que decir si es forma o color: si no, falla `EditRecipeTests`.
