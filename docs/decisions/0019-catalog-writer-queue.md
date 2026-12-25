# ADR-0019 · Una cola para escribir en el catálogo, y las miniaturas pequeñas en su propia base de datos

**Contexto.** Importar 4 000 fotos escribía con ocho trabajadores a la vez. SQLite admite un solo escritor: los demás duermen hasta 100 ms y vuelven a probar, sin orden, y ahí se iba la mayor parte del tiempo. Además:

- Cada foto era una transacción, y cerrar una transacción cuesta varias veces más que el cambio.
- Cuando el registro (WAL) se llena, SQLite lo pasa a la base de datos dentro del `COMMIT` que lo llena. Con el disco ocupado eso tardaba de 4 a 11 s, con todos los trabajadores detrás: una importación de 2 s se iba a 37 s.
- Las miniaturas de la cuadrícula eran un archivo por foto: abrir, escribir, cambiar de nombre y, al desplazarse, volver a abrir uno por mosaico.

**Decisión** (`SqliteDb`).

- **Turno.** Dentro de la app hay una cola por archivo de base de datos. Nadie espera dormido: el turno pasa al siguiente en cuanto termina el anterior.
- **Las escrituras pequeñas comparten transacción** (`WriteTogetherAsync`): el que tiene el turno escribe también lo que los demás tienen esperando, hasta 64. Cada una va en su `SAVEPOINT`: la que falla se deshace sola y las otras se guardan. Cuando la llamada termina, el cambio está confirmado, igual que antes.
- **El paso del registro a la base de datos se hace aparte**, con otra conexión y en modo `PASSIVE`, que no detiene a quien escribe. El automático de SQLite queda como red de seguridad, a 256 MB.
- **Miniaturas de 360 px en `thumbs/small.db`** (`SqliteThumbnailStore`), con la misma cola. No va en el catálogo: así las copias del catálogo siguen siendo pequeñas y borrar la caché es borrar un archivo. Las grandes siguen en archivos.

**Medido** con el mismo laboratorio (`tools/perf-lab`), alternando las dos versiones: ver `docs/PERFORMANCE.md`.

**Alternativas.**
- *Un hilo propio para escribir*: lo mismo con más piezas; el turno sale gratis con un semáforo.
- *`synchronous = OFF`*: más rápido, y un corte de luz puede estropear el catálogo. No.
- *Lotes con temporizador*: retrasa la escritura que va sola, que es la que espera el usuario.

**Consecuencias.**
- El trabajo de `WriteTogetherAsync` puede ejecutarse en el flujo de otro y repetirse si el catálogo estaba ocupado: no puede leer estado ambiental (ADR-0018) ni tener efectos fuera de la transacción.
- Si `small.db` se estropea, se descarta y las miniaturas se hacen otra vez: no contiene nada que no se pueda rehacer.
- Las bibliotecas de la 0.2.0 tienen las miniaturas en archivos: se siguen leyendo.
