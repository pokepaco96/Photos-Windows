# ADR-0018 · Un trabajo largo se queda en la biblioteca en la que empezó

**Contexto.** Los servicios preguntan por «la biblioteca actual» (`ILibraryContext`) cada vez que leen o escriben. Importar, copiar o hacer miniaturas son cientos de esas preguntas a lo largo de minutos. Si el usuario abría otra biblioteca a la mitad, el resto del trabajo seguía en la nueva: fotos registradas en un catálogo y copiadas en la carpeta del otro.

**Decisión.** `ILibraryContext.Pin(biblioteca)` fija la biblioteca para el flujo asíncrono que lo llama y todo lo que ese flujo lance (`AsyncLocal`), hasta que se libera. Cada trabajo largo empieza con `using var pin = _context.Pin(library)`. La interfaz y lo demás siguen viendo la que esté abierta.

Con eso, cambiar de biblioteca durante una importación es seguro: la importación termina en la suya. El bloqueo entre procesos (`library.lock`) es otra cosa: impide que dos copias de la app abran la misma biblioteca.

**Alternativas.**
- *Pasar la biblioteca como parámetro a todos los métodos*: es lo más explícito, pero cambia la firma de casi todos los repositorios y se vuelve a olvidar en el siguiente método.
- *Prohibir cambiar de biblioteca mientras haya trabajo*: una copia de seguridad puede durar una hora.

**Consecuencias.**
- `AsyncLocal` no llega a lo que se ejecuta en el flujo de otro. Por eso las escrituras que se agrupan (ADR-0019) reciben la ruta del catálogo y no pueden preguntar cuál es el actual.
- Un trabajo largo nuevo tiene que fijar su biblioteca. `RobustnessTests` abre otra biblioteca durante una importación y con miniaturas en cola, y comprueba que nada cae en ella.
