# Upgrades por producto

Cada línea de catálogo puede conservar un `ProductUpgrade` opcional. La interfaz
usa el check **Es upgrade** y un único diálogo de búsqueda de la licencia base.
El destino sigue siendo el producto de la línea; al desmarcar se restauran su
costo y precio sugerido originales. Hardware conserva su flujo habitual.

## Cálculo

- `CostUnit` es el costo diferencial: destino menos base, con hasta cuatro decimales.
- Margen y acelerador del destino se aplican sobre ese diferencial.
- Cantidad, meses, IVA, tipo de negocio y prorrateo conservan sus reglas actuales.
- Con prorrateo, el controlador conserva CrossSale y aplica días/365 una sola vez
  a la utilidad. Los totales de venta mantienen la semántica actual de la calculadora.
- Se validan la selección, la diferencia positiva y los términos de facturación
  expresados en las descripciones. El catálogo de la calculadora utiliza USD.
- No se consultan precios al recalcular o reabrir: los precios seleccionados
  forman parte del escenario, aunque posteriormente cambie el catálogo.

## Persistencia y compatibilidad

El upgrade no necesita columnas ni tablas nuevas. En los registros de tipo
línea de `cr07a_negocioscomerciales`, `cr07a_linesjson` conserva el objeto opcional
`{ "Upgrade": { ... } }` junto a los campos económicos ya existentes. Se lee y se
escribe dentro de las operaciones actuales. Los registros sin upgrade mantienen
sus hashes y su comportamiento anterior. Cambiar la licencia base invalida los
resultados y exportaciones guardados mediante el hash económico.

El snapshot acompaña la duplicación, el guardado, la propuesta, Excel y la
solicitud de aprovisionamiento. La descripción completa de todas las solicitudes
utiliza el formato JSON que Puntajes ya admite; las notificaciones mantienen
tablas legibles con decimales. Power Automate acepta números decimales para
importes, margen, puntos y factor de prorrateo. Solo cantidades y duración
mantienen el contrato entero.

El flujo **Aprovisionamientos** guarda `DetallePuntajes`, compuesto por la
cabecera exacta, `lineItemsJson` y el identificador del negocio. La tabla del
resumen para aprobación no es una fuente de datos para Puntajes. El cambio
versionado se prepara y publica con `scripts/Update-ProvisioningScoreContract.ps1`,
con respaldo y comparación del estado vigente antes de actualizar. No cambia
las conexiones, destinatarios ni aprobaciones existentes y no añade consultas.

El campo existente `cr07a_contractrecord1.cr07a_score` debe tener precisión 2
para conservar los centésimos calculados. La configuración anterior, precisión 1,
redondeaba de nuevo al guardar en Dataverse aunque el JSON fuera exacto.
`scripts/Ensure-ScorePrecision.py` verifica la solución existente, respalda la
definición, actualiza únicamente esa precisión y publica la tabla. La definición
leída del entorno queda versionada en `docs/dataverse/score-precision.json`;
`score-precision.export.xml` es el fragmento de la columna extraído de la
exportación generada por Dataverse y desempaquetada con PAC (evidencia, no un
paquete de importación independiente).

`scripts/Repair-ScoreSubmissionSnapshot.py` restaura únicamente el negocio
pendiente autorizado a partir de su solicitud original, con control de versión
`If-Match` y lectura posterior. No cambia su estado de verificación. Si una
reparación anterior sufrió el redondeo de la columna, `--complete-score-only`
permite completar solo el puntaje después de corregir la precisión, siempre que
el resto del registro coincida exactamente con el respaldo y la solicitud.

Las ejecuciones que ya esperaban aprobación conservan su definición anterior;
publicar el flujo corrige los nuevos envíos, sin reenviar ni aprobar solicitudes.

Para no perder líneas ni metadatos, los snapshots de Puntajes con upgrades que
superan 4.000 caracteres se conservan íntegros como gzip/base64 dentro del mismo
campo, con marcador `Encoding: gzip-base64-v1` y su `Version` original. La lectura
expande ese formato antes de deserializar. Los registros existentes no cambian.
La lectura de comisiones de Nómina utiliza la misma expansión del snapshot.
Si incluso la representación comprimida excede la capacidad existente, la
operación devuelve un error explícito en lugar de eliminar información.

## Consultas y comprobaciones

Ambos buscadores comparten una caché de 40 búsquedas durante dos minutos y una
promesa por búsqueda en curso. Hay un mínimo de dos caracteres, debounce y
descarte de resultados obsoletos. Abrir, editar, confirmar o quitar un upgrade,
calcular y reabrir un escenario no agrega consultas de catálogo.

Las pruebas cubren cálculo mixto, prorrateo, multiplicadores, precisión,
validaciones, hashes, persistencia estructurada, IVA, Excel, propuesta, conversión
de aprovisionamiento a Puntajes, snapshots grandes y caché de búsquedas.
`scripts/Test-CalculatorUpgrades.js` verifica el contrato del módulo de interfaz.
