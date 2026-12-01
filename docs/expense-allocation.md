# Distribución de gastos por centro de costo

Módulo de la calculadora en `/ExpenseAllocation`, disponible en **Gerencia → Distribución de gastos**. Parte del commit de producción `e0e999c069700c7defc305cda266bdd941f3568f`. El permiso `645250028` se concedió a Daniel Vargas y Sebastian Ruiz conservando sus permisos anteriores.

## Uso

- **Semanal:** gastos ingresados entre lunes y domingo, incluidos automáticos y confirmados, más pendientes anteriores ingresados desde la activación del módulo. El correo abre la semana anterior completa. El histórico antiguo se consulta por separado.
- **Histórico:** todos los gastos activos, con filtros por proveedor, NIT, número, concepto, categoría y revisión.
- **Período específico:** selector de mes o fechas inicial/final. Se filtra por fecha de emisión, con límites inclusivos en hora de Bogotá. Por ejemplo, diciembre de 2025 o diciembre de 2026.
- **Revisar:** elegir centro, subdivisión y porcentaje por destino. Los valores se calculan sobre `cr07a_totalantesdeiva` (total menos IVA), que conserva su fórmula original. El editor permite los cinco centros simultáneamente y varias subdivisiones de un mismo centro.
- **Guardar borrador:** permite un reparto parcial. **Enviar revisión:** exige exactamente 100 %. Se puede confirmar un lote de hasta 25 repartos completos. Los ajustes a una distribución confirmada requieren un motivo.
- **Reglas:** crear, editar o desactivar condiciones de categoría, NIT y concepto. También se puede crear una regla al guardar un gasto. Se conservan las distribuciones guardadas; una regla propone el reparto de los gastos que todavía no tienen distribución.

## Catálogo y reglas iniciales

Se conservaron los cinco identificadores existentes y se completaron las 30 subdivisiones faltantes, usando los identificadores de Siigo. La interfaz presenta código y nombre completo, combinando:

| Centro | Nombre |
| --- | --- |
| 101 | Cloud |
| 102 | Copiers |
| 103 | Boris |
| 104 | Servicios Profesionales |
| 105 | Hardware |

Cada centro tiene `00 Ventas`, `01 Tecnología`, `02 Comercial`, `03 Administración y Finanzas`, `04 Soporte`, `05 Marketing` y `06 Business Development`: 35 destinos en total.

Las tres reglas iniciales asignan Licenciamiento a **101-01 Cloud · Tecnología** para los NIT verificados de XCB de Colombia, BR GLOBAL y NEXSYS. La categoría por sí sola no activa ese reparto: se encontraron proveedores de otros conceptos registrados en Licenciamiento. El resto queda pendiente de porcentajes o de una regla aprobada por el revisor; no se inventan porcentajes para gastos compartidos.

Las condiciones de una regla se combinan con AND. El concepto admite alternativas separadas por `|`, con coincidencia literal sin distinguir mayúsculas o tildes. El NIT se normaliza a dígitos. Se elige primero la regla más específica (NIT, concepto y categoría); entre reglas de igual especificidad gana la menor prioridad numérica. Un empate queda pendiente, con explicación visible. La vigencia se evalúa contra la fecha de emisión, o ingreso si no tiene emisión.

## Persistencia y control de cambios

En `cr07a_gastodelaempresa`, `cr07a_distribucionestado`, `cr07a_distribucionrevision` y `cr07a_distribucionjson` guardan la distribución vigente. Los importes, categorías, campos históricos Cloud/Copiers y demás datos originales se conservan.

Las vistas de gastos y sus dos formularios principales muestran **Cloud (%)**, **Copiers (%)**, **Boris (%)**, **Servicios Profesionales (%)** y **Hardware (%)**, en lugar de los dos importes históricos. Cada porcentaje suma las subdivisiones de su centro. La columna **Revisión de distribución** distingue Pendiente, Borrador y Confirmado. Sin distribución guardada, los porcentajes están vacíos; en un reparto guardado, los centros sin participación muestran cero. Solo un confirmado debe sumar 100 %.

Los cinco decimales `cr07a_porcentajecloud`, `cr07a_porcentajecopiers`, `cr07a_porcentajeboris`, `cr07a_porcentajeserviciosprofesionales` y `cr07a_porcentajehardware`, junto con `cr07a_distribucionrevisionestado`, se actualizan en el mismo changeset que el snapshot, sin consultas adicionales. Se muestran como solo lectura en los formularios: los porcentajes se editan desde la calculadora, conservando el historial. Una corrección también pone a cero los centros que dejaron de participar.

- `cr07a_gastodistribucion`: partidas por gasto, centro, porcentaje, valor y revisión, con lookups reales a gasto y centro.
- `cr07a_gastoregla`: reglas, vigencia, prioridad y porcentajes.
- `cr07a_gastorevision`: registro de revisiones, autor, fecha, motivo y snapshot; también registra cambios de reglas y el estado del correo semanal.

Las partidas son revisiones inmutables. Para informes, tomar solamente las partidas cuya revisión coincide con `cr07a_distribucionrevision` del gasto y cuyo estado sea `confirmed`; **no sumar todas las revisiones**. El snapshot vigente permite abrir el editor sin consultar las partidas. El historial carga las últimas 20 revisiones solo a petición.

Un borrador puede contener un centro sin subdivisión (`101` a `105`). Conserva sus porcentajes e importes calculados, y la interfaz muestra **Subdivisión pendiente**. No se puede confirmar ni convertir en regla hasta seleccionar destinos completos. Las partidas de estos borradores conservan el código del centro y dejan el lookup de subdivisión vacío. No se atribuyen implícitamente a Ventas, Tecnología u otra área.

La migración aprobada de 2026 recupera 870 repartos de Cloud/Copiers y conserva los otros 124 pendientes. `scripts/import_expense_legacy_percentages.py` exige el SHA-256 del listado aprobado, revalida los datos de origen y guarda porcentajes, snapshot, revisión y partidas en changesets con ETag. Usa identificadores deterministas para reanudar sin duplicar y deja los repartos como borradores con subdivisiones pendientes. Los importes originales se conservan; los importes distribuidos se calculan sobre la base antes de IVA. La conciliación de porcentajes también admite estos borradores.

El servidor vuelve a leer el gasto y exige su ETag original. Porcentajes y valores se validan y calculan nuevamente; la interfaz no controla el importe guardado. Un changeset atómico guarda gasto, revisión y partidas. Cualquier conflicto cancela el lote. El redondeo usa dos decimales y asigna el residuo al destino con mayor porcentaje, conservando exactamente la suma, también en ajustes negativos.

El permiso se valida en el controlador y los POST requieren antiforgery. Los datos se consultan con la aplicación de la calculadora, en el entorno Digital Tech; el catálogo no es público.

## Consultas y correo

FetchXML pagina y filtra en servidor, 25 gastos por página, con orden estable y paging cookie. El catálogo se almacena en caché durante 60 segundos, las páginas 30 segundos y MSAL reutiliza el token de aplicación. Una carga fría usa dos consultas de catálogo y una de gastos; una página nueva con catálogo vigente usa una consulta. Cambiar porcentajes no consulta Dataverse. Un guardado normal usa lectura previa, changeset y lectura de confirmación; no refresca innecesariamente el catálogo.

`ExpenseAllocationWeeklyWorker` revisa el reloj cada minuto sin consultar Dataverse hasta el vencimiento. Primer envío: **lunes 7 de diciembre de 2026, 14:00 America/Bogota**. Destinatario: `dvargas@digitaltechcolombia.com`, remitente operativo: `cartera@digitaltechcolombia.com`. Usa el mismo servicio Graph de correo de la calculadora.

Una clave determinista semanal y `If-None-Match: *` impiden duplicados entre instancias y reinicios. Si Microsoft no confirma el envío, queda `uncertain` para revisión operativa, sin reintento automático que pueda duplicarlo. `sent` significa aceptación por Graph, no confirmación de lectura. La configuración admite `ExpenseAllocation:WeeklyEmailEnabled`, `FirstMonday`, `Recipient`, `Sender` y `PublicUrl`. Requiere `Migration:BackgroundWorkersEnabled=true` y App Service activo.

## Aprovisionamiento y validación

`scripts/provision_expense_allocation.py` usa el SDK Python oficial para datos y relaciones. Requiere sesión Azure CLI del tenant Digital Tech y los catálogos congelados de centros Siigo y gastos. Por defecto inspecciona; `--apply` ejecuta el esquema y las cargas. `--output` controla el respaldo. No modifica distribuciones históricas. La solución `CotizadorInternoCRM` exportada de producción queda desempacada en `solutions/CotizadorInternoCRM`, incluyendo las dependencias ya existentes de facturación y centros.

`scripts/provision_expense_percentage_views.py` publica el resumen porcentual en modo `schema --apply`, lo verifica con `verify` y reconcilia el histórico con `backfill --apply`. El respaldo se guarda en `--output`. La reconciliación toma exclusivamente los snapshots guardados, actualiza las seis columnas del resumen con ETag y reintenta tras releer si hubo una edición concurrente; nunca convierte los antiguos importes Cloud/Copiers en porcentajes.

Verificación: suite .NET, recorrido de navegador aislado sobre la vista Razor real (escritorio y móvil), consultas reales con el usuario de aplicación y prueba temporal de guardado con limpieza de sus propios registros. Se verifican cinco destinos, redondeo, borrador, confirmación, ajuste con motivo, conflictos de ETag, reglas, auditoría y reclamación única de correo. El correo real no se adelanta: comienza en la fecha programada.
