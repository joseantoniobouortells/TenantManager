# Tenant Manager: memoria técnica

Lo que hay que saber para cambiar el código sin romper una regla que no se ve al leerlo. Las reglas de trabajo están en `AGENTS.md`, los requisitos en `docs/specs/` y el historial en Git.

**Cómo usarla:** lee «Avisos generales» y la sección de tu tarea.

**Cómo mantenerla:** describe cómo funciona hoy, por temas. Al cambiar algo, corrige o sustituye la frase afectada; no añadas entradas con fecha, listas de archivos ni resultados de pruebas. Si una decisión se ve en el código o está en una especificación, no la repitas aquí.

## Avisos generales

- **Fechas:** compara siempre días (`.Date` o `DateOnly`), nunca `DateTimeOffset` completos. Algunas fechas antiguas están guardadas sin zona horaria y una comparación con hora pierde el último día.
- **EF Core y SQLite:** las comparaciones entre `DateTime` y `DateTimeOffset` no se traducen a SQL. Carga los datos en memoria y filtra después. Materializa una consulta antes de lanzar otra dentro del bucle.
- **Migraciones:** quitar una columna recrea la tabla y puede perder datos. Avisa y prepara el traspaso de datos antes. Ya ocurrió al mover la habitación de `Tenant` a `RentalContract`.
- **Contratos variables:** carga `RentalContracts` con `.Include(c => c.ExpenseOverrides)`. Sin ello se ignoran en silencio los porcentajes por categoría.
- **Leer no escribe:** el Panel y las listas no reparan ni modifican datos al cargarse.
- **Textos e idioma:** usa `DynamicResource` con claves en `es.axaml` y `en.axaml`. Un converter no se vuelve a evaluar al cambiar de idioma; expón indicadores en el elemento y deja que la vista elija el texto. Si un ViewModel busca u ordena por un texto traducido, debe recalcular con `SettingsViewModel.LanguageChanged`, que se lanza con los textos nuevos ya cargados.
- **Rutas personales y registros:** `src/` no contiene rutas `/Users/` ni escribe los ajustes en archivos de depuración.

## Contratos y vigencia

- El contrato es el centro del modelo: habitación o plaza de garaje (una de las dos), renta, fianza, día de pago y gastos. `Tenant` no tiene estado propio; está activo si tiene un contrato vigente.
- La fecha de fin es obligatoria en los contratos nuevos. La que muestra la lista es la de la prórroga con inicio más reciente.
- **Prórroga nueva:** copia alquiler y gastos de la prórroga que empieza más tarde o, si no hay, del contrato guardado, no de su formulario (`ContractExtensionDefaults`). Un alquiler 0 se puede guardar, con aviso.
- **Borrar un contrato:** usa `TryDeleteContract`, que borra también sus prórrogas. No hay clave foránea entre ambos, así que `TryDelete` las dejaría sueltas. Puede haber prórrogas sueltas de borrados antiguos.
- **Vigencia:** `ContractActivityRule` es la única regla. Inicio y fin incluidos.
  - `IsActiveByPeriods` evalúa por separado el contrato y cada prórroga. Lo usa el Panel.
  - `IsActiveBySpan` incluye además los huecos hasta el fin efectivo. Lo usan la lista y el asistente (`SemanticDomainResolver.IsContractActive`).
- **En los huecos difieren a propósito.** El Panel da inactivo. Antes de una prórroga cerrada, lista y asistente dan activo. Antes de una sin fin que no ha empezado, solo la lista da activo. Con una cerrada seguida de otra sin fin, el asistente da activo en el primer hueco e inactivo en el segundo; la lista, activo en ambos. Fuera de los huecos coinciden siempre.
- `GetEffectiveEndDate` ignora las prórrogas sin fin. Un contrato puede estar activo aunque la fecha mostrada haya pasado.
- **Próximos a terminar** (`UpcomingContractEndingsCalculator`): de hoy al día 60, ambos incluidos, con el último fin entre contrato y prórrogas. Si alguno no tiene fin, no se lista. Tampoco si el mismo inquilino sigue en la misma unidad, como tarde al día siguiente, con un contrato que termina después o no tiene fin.
- Para probar fechas, `SemanticQueryExecutor`, `DashboardViewModel` y `ContractListViewModel` aceptan un reloj opcional.

Especificaciones: `contracts-view-simplification`, `upcoming-contract-endings`, `room-rent-history`.

## Cuotas, pagos y saldos

- **Las cuotas pendientes no se guardan.** Se calculan cruzando contratos y pagos. La aplicación solo guarda pagos `Paid` y `Partial`, pero la base puede conservar los valores 3 (atrasado) y 4 (exento) de versiones antiguas. Los 0 (pendiente) los borra la migración `RemovePendingPayments`. Un valor nuevo de `PaymentStatus` necesita indicador, texto en la lista y en el selector del formulario, y clave `Payment<Estado>StatusText` en ambos idiomas: la búsqueda y el orden la componen con el nombre del valor.
- **Un solo cálculo:** `ExpectedChargeCalculator` sirve a Pagos, Panel, explicación y asistente. No dupliques la regla en un ViewModel.
- **Facturas:** una cuota variable del mes M usa las facturas repercutibles registradas en M, no las del mes anterior.
- **Cobertura** (`ContractCoverageEvaluator`): sin contrato en M no hay cuota. La cobertura de M-1 decide los gastos:
  - completa: se proponen;
  - parcial: aviso y confirmación manual antes de guardar, sin prorratear;
  - ninguna, como en el primer mes: 0 €.
- **Porcentajes:** el de la categoría (`ContractExpensePercentageOverride`) sustituye al del contrato. Las plazas de garaje no tienen gastos. Un `FixedExpenseAmount` que quede en un contrato variable se ignora.
- **Redondeo:** cada factura se redondea a dos decimales con `AwayFromZero` y luego se suma. 10,344 + 3,344 son 13,68.
- **Saldo** (`TenantBalanceCalculator`): solo meses anteriores por devengo, no por fecha de cobro, del mismo inquilino y vivienda. Al editar un pago se excluye el propio pago.
- **Crédito:** el importe sugerido nunca es negativo. Con 400 € a favor y una cuota de 320 €, se sugieren 0 € y quedan 80 €.
- **Formulario de Pagos:** abrir un pago guardado o cambiar su estado no modifica importe ni fecha de cobro. Por eso `EditPayment` asigna los campos bajo `_isLoadingForm`. En pagos nuevos se respeta lo que escribió el usuario. Cambiar de pestaña recarga los pagos con el formulario abierto: `LoadPayments` lo enlaza con el registro recargado para que se guarde.
- **Vivienda del formulario:** el formulario de Pagos pertenece a la vivienda en la que se abrió (`_formPropertyId`). Inquilinos, cuota propuesta y saldo salen siempre de ella; las listas, los pendientes y la explicación, de la vivienda cargada. Con otra cargada, «Guardar» no escribe, el formulario sigue abierto y se muestra un aviso (`IsFormFromAnotherProperty`); al volver a la original se guarda con normalidad.
- **Pago que cambia con el formulario abierto:** al abrirlo se recuerda lo que había en la base y «Guardar» lo compara otra vez dentro de su transacción. Si ha cambiado, por ejemplo al aceptar un cobro, no escribe y se muestra un aviso (`IsEditedPaymentChanged`): guardar borraría lo registrado. Para mostrar cobros recién registrados usa `RefreshPayments`, que conserva la selección; `LoadPayments` la pierde. `RefreshPayments` cierra además la confirmación de borrado, porque el pago que se iba a borrar puede tener ya un cobro nuevo. Los dos actualizan el saldo anterior del formulario abierto sin tocar lo escrito; en un pago nuevo, un importe que sigue siendo el sugerido cambia con el saldo.
- **Explicación** (`ChargeExplanationService`): determinista y de solo lectura. Un pago guardado muestra sus importes; no conserva el desglose por factura, así que el recálculo es orientativo y solo se añade si se pide. `Notices` y `NoticesEn` llevan los mismos avisos en el mismo orden.

Especificaciones: `payment-editing-and-balance-integrity`, `dashboard-payment-integrity`, `expense-overrides`, `charge-explanation`, `variable-expense-percentage`.

## Gastos

- El concepto es texto libre; la categoría es una entidad. `IsChargeableToTenant` decide si se repercute.
- Para mostrar gastos recién registrados, usa `AddNewInvoices`, que conserva la selección y los filtros. `LoadInvoices`, que se ejecuta en cada cambio de pestaña o de vivienda, restablece la selección y los filtros de categoría y año, no la búsqueda ni el orden, y vacía el seguimiento de EF Core. Respeta el formulario abierto: enlaza el gasto en edición con el registro recargado y restaura la categoría elegida. Si el gasto ya no existe, guardar no crea otro. Borrar un gasto solo cierra el formulario si es el que está abierto.
- El formulario pertenece a la vivienda en la que se abrió. Con otra vivienda cargada, «Guardar» no escribe, el formulario sigue abierto y se muestra el mismo aviso que en Pagos; al volver a la original se guarda con normalidad.

## Panel, listas y exportación

- **Ingresos previstos:** se prorratean por los días de contrato del mes siguiente.
- **Listas:** búsqueda, filtro y orden se aplican en memoria sobre una copia (`_allPayments`, `_allInvoices`…).
- **Selección:** recargar una lista de Avalonia con `Clear()` borra la selección. Guarda el identificador y vuelve a seleccionar si el formulario debe seguir abierto. Al terminar de editar un contrato, pon `SelectedItem = null`. Si vuelves a seleccionar con un formulario abierto, asigna el campo y notifica: la propiedad lo abriría otra vez y perdería lo escrito.
- **Formularios abiertos:** cambiar de pestaña o de vivienda recarga todas las listas. En Habitaciones, Garajes, Inquilinos y Contratos, con sus prórrogas, el formulario se conserva como en Gastos y Pagos: se enlaza con el registro recargado y solo se guarda en la vivienda en la que se abrió (`_formPropertyId`). Comprueba la vivienda antes de la primera escritura. Los desplegables del contrato salen de la vivienda del formulario; una habitación o plaza inactiva solo aparece si es la del contrato en edición o la que ya estaba elegida. Una sección nueva debe hacer lo mismo. Viviendas conserva su formulario, y vuelve a seleccionar su fila, al activar, desactivar o borrar otra.
- **Prórroga abierta:** «Guardar» y «Cancelar» del contrato, «Nuevo Contrato» y elegir otro contrato no hacen nada mientras el formulario de prórroga esté abierto, y se muestra un aviso (`HasOpenExtensionNotice`) hasta que se cierre. La selección vuelve al contrato de la prórroga; un `null` no cuenta como elección, porque lo pone la recarga. Cuando un ViewModel rechaza una selección, la vista la compara de nuevo en `SelectionChanged` con `Dispatcher.Post`. Borrar el contrato sí cierra los dos formularios.
- **Guardados que fallan:** guarda con `TrySaveChanges` y borra con `TryDelete` (`SafeSaveExtensions`), nunca con `SaveChanges` directo. Si la base rechaza el cambio, deshacen lo pendiente sin dejar de seguir las filas de la lista ni el registro en edición. No lo sustituyas por `ChangeTracker.Clear()`: reintentar no guardaría nada. El formulario sigue abierto con sus valores, así que el guardado no debe modificar los campos `Edit…`. Los avisos son indicadores (`HasSaveError`, `HasDeleteError`…). Pagos guarda con su propio código, porque además comprueba el registro en la misma transacción.
- **Confirmación de borrado:** recuerda el identificador, no el registro. Sigue abierta al recargar la misma vivienda, aunque la lista ponga la selección a `null`, y si el borrado falla; se cierra sin borrar al cambiar de vivienda o seleccionar otra fila. Viviendas no se recarga con las demás secciones: `MainViewModel.RefreshAll` le comunica la vivienda activa con `SetActiveProperty`, que solo cierra la confirmación si cambia el identificador. Solo puede quedar seleccionada, y borrarse, una prórroga del contrato cargado. El botón de borrar de los formularios de Contratos y Gastos no lleva parámetro: borra el registro en edición, y nada si es nuevo o hay otra vivienda cargada. En Pagos se pueden borrar varios a la vez (Supr o Retroceso), con la misma confirmación: se borran todos o ninguno, y el formulario solo se cierra si su pago es uno de ellos.
- **CSV** (`Core/Services/Export`): exporta las filas visibles con sus filtros y su orden. En Pagos, solo los guardados. Sin identificadores, notas ni rutas. Un texto que empieza por `=`, `+`, `-` o `@` lleva un apóstrofo delante. El formato no depende del sistema.

Especificaciones: `csv-export`, `ui-refactor`.

## Asistente de IA

- **Privacidad:** el modelo no accede a la base. `SafeContextBuilder` le pasa solo lo necesario, sin teléfonos ni correos. No genera SQL.
- **Recorrido:** `SemanticRequest` interpreta la pregunta; `SemanticQueryPlan` se valida contra un catálogo cerrado, se ejecuta en la vivienda activa y se responde con texto determinista. Son dos llamadas al modelo: las pruebas deben simular ambas respuestas.
- **El código corrige al modelo** en `AiQueryService`: activo o inactivo, año, idioma, «cada uno» como lista y filtros inventados. Busca primero el nombre exacto del inquilino y después el diminutivo.
- **Periodos:** una consulta anual no hereda el mes de la conversación y lo borra del contexto.
- **Cliente local:** HTTP compatible con OpenAI, sin SDK. Espera hasta 60 s. Los planes usan 1024 tokens; con menos, algunos modelos cortan el JSON. Se eliminan los bloques `<think>`.
- **Evaluación:** `TenantManager.Evaluation` tiene los modos `validate` y `live`, con datos simulados.

### Explicar una cuota

- El plan es `payments` + `list` con la proyección `chargeExplanation`. El modelo no aporta importes ni texto.
- **Seguimientos** («¿Y la del mes pasado?»): `ChargeExplanationRequestResolver.IsRecognizedFollowUp` los resuelve sin el modelo. Sin conector, es una pregunta nueva que interpreta el modelo; aun así, «Explícame la cuota anterior» tras una explicación cuenta desde el mes explicado y conserva a su inquilino. Un año solo no basta.
- **Inquilino:** el que devuelve el modelo nunca basta. `ChargeExplanationNameReader` busca a la persona nombrada; si no se nombra a nadie, usa la de la conversación. Si no existe o es ambiguo, pide aclaración. Una pregunta sin «y» sobre la cuota anterior o siguiente solo conserva al inquilino explicado si no lleva complemento de posesión («de», «del», «of», «'s», «for the») o si es uno de los neutros: periodo, la propia cuota, «este inquilino», «ella», la vivienda o el alquiler. Cualquier otro («del nuevo», «del último inquilino») pide el inquilino, aunque el modelo devuelva al explicado. También lo pide un adjetivo usado como persona («que paga el nuevo», «the new one paid»; `AdjectiveAsPersonPattern`), salvo que le siga un sustantivo («el último mes»); «la anterior» solo es una persona junto a un verbo como «paga» o «debe». Los neutros se amplían en `NeutralPattern` y `NeutralComplementPattern`.
- **Qué es un nombre:** en un seguimiento, toda palabra fuera del vocabulario. En una pregunta completa, además debe llevar mayúscula a mitad de frase, preposición o posesivo, o ir junto a otro nombre. «Habitación» nunca lo es. «Ella», «her» y «hers» mantienen al inquilino; «él», «his» y «him» piden aclaración.
- **Listas de palabras:** si falta una común, pide una aclaración innecesaria. Los temas de otras consultas están en `OtherSubjectPattern` y `OtherTopicWords`. Los sustantivos corrientes van en `FillerNouns`, no en `FillerWords`: una palabra de `FillerWords` detrás de «la anterior» deja la cuota como tema.
- **Meses que son nombres:** junto a un nombre cuentan como apellido («Laura Mayo»), salvo que lleven año. «¿Y la de Julio?» pregunta a cuál se refiere.
- **Año:** en una pregunta nueva, la última vez que ocurre el mes, hasta el mes siguiente a hoy. En un seguimiento, el más cercano al mes explicado; a seis meses justos, el anterior.
- **Periodos relativos:** «mes pasado» y «hace N meses» cuentan desde hoy. «Mes anterior» y «mes siguiente», desde el mes explicado en un seguimiento. «Anterior», «pasada», «last», «siguiente», «próxima» o «que viene», referidos a la cuota («¿Y la anterior?»), son un mes antes o después del explicado, también en una pregunta completa («Explícame la cuota anterior»), o de hoy si no se ha explicado ninguna. No cuentan si se refieren a otra cosa («el inquilino anterior», «la anterior factura») o a una comparación («como la anterior», «más que la anterior»); en una pregunta completa solo vale la primera cuota mencionada («por qué la cuota es más alta que la anterior» pide la actual). Si no está claro a qué se refieren («¿Y el anterior?»), pide el mes; «la del inquilino anterior» conserva el explicado. «Que viene de los gastos» indica procedencia y no mueve el mes; «que viene de Marco», sí. Si se indica un año que no contiene ese mes contiguo, se usa el mes explicado en ese año; si no se ha explicado ninguna cuota, sale el mes actual cuando el año es el de hoy y, si no, pide el mes. «Hace un año» es el mismo mes un año antes. Sin mes se usa el actual; con varios, pide aclaración.

Especificaciones: `assistant-charge-explanation`, `local-ai-assistant`, `local-ai-semantic-query-planner`, `semantic-request-layer`, `ai-evaluation-dataset`.

## Informes

- `ExecutiveReportGenerator` (Core) genera Markdown y PDF sin librerías. El tipo de informe se elige por la pregunta.
- **PDF:** `Td` es relativo a la posición anterior. Usa un bloque `BT…ET` por tarjeta y `dx 0 Td` entre columnas; si no, el texto sale de la página. Los números, siempre con `InvariantCulture`.

Especificaciones: `dynamic_executive_reports_spec`, `executive_report_export_plan`.

## Servidor MCP

- **La base, solo lectura:** `ReadOnlyDatabaseFactory` abre con `Mode=ReadOnly` y `query_only`. Exige una ruta explícita y no crea ni migra la base.
- **Depende de la aplicación:** HTTP en `127.0.0.1` mientras está abierta. `--bridge` conecta `stdio` con ella, nunca abre SQLite ni arranca otro servidor, y devuelve `-32001` si está cerrada.
- **stdio:** un JSON por línea. `stdout` es solo para el protocolo; los avisos van a `stderr`. Al recibir EOF se cierra, aunque quede una respuesta por enviar.
- **Seguridad:** token persistente con permisos `0600`, fuera de los ajustes. Se comprueba `Host` y se rechaza toda petición con `Origin`.
- **Cierre:** `LocalMcpHttpServer` usa `ConfigureAwait(false)` en todas las esperas y no captura las señales del proceso. Si se pierde, la aplicación se bloquea al salir. El cierre tiene un límite de 2,5 s.

Guía: `docs/mcp-server.md`. Especificación: `mcp-readonly-server`.

## Extractos bancarios

- **Lectura** (`BankSpreadsheetReader`): `.xlsx`, `.csv` y `.tsv` sin librerías, con límite de tamaño descomprimido y fechas de Excel 1900 y 1904. Si falla, la vista previa devuelve `spreadsheet_parse_error` con un texto fijo, nunca el de la excepción.
- **Acceso a archivos** (`BankImportFileAccessGuard`): ruta absoluta sin `~`, carpetas permitidas y 10 MiB, o el contenido en base64. Los errores son textos fijos, porque el de una excepción puede contener la ruta. Si macOS niega el acceso, `File.Exists` devuelve `false`; se distingue como `os_permission_denied`.
- **Asignaciones de columnas:** se guardan fuera de SQLite, con confirmación, y rechazan números de cuenta.
- **Vista previa:** avisa, no decide. No descarta duplicados, no cambia fechas ni convierte divisas. Las categorías se buscan por palabra completa: «gastos» no es «gas».
- **Fecha de generación:** solo de una fila que la indique, nunca del nombre del archivo ni de un filtro.

Especificación: `bank-statement-import-preview`.

## Registro de gastos por MCP

- **Separación:** `ExpenseRegistrationCoordinator` es de la aplicación y puede aceptar. El servidor MCP solo recibe `App.ExpenseProposals`, que no puede. Sin coordinador, las herramientas devuelven `write_unavailable`. El parámetro es opcional: una llamada a `StartAsync` que lo olvide compila igual.
- **Importe:** sale siempre del archivo. `StatementAmountReader` rechaza lo ambiguo, como `12.345` o `1,234`. Admite `45.130000000000003` solo si es el mismo `double` que 45,13. Comprueba la celda completa, porque la vista previa une las cifras de `12 € 50` y `12 50`: el signo y el euro solo valen antes o después del número, y un espacio interior solo como separador de miles. Además, calcula por su cuenta el número escrito, y el importe que leyó la vista previa debe coincidir con él en valor absoluto. Lo demás es `invalid_amount`, también un símbolo suelto (`49,07 %`). En las celdas asignadas a importe, cargo y divisa, una palabra que no sea el euro se rechaza como divisa no reconocida (`other_currency`), porque la lista de divisas nunca es completa; un traspaso, una devolución o un ingreso conservan su motivo.
- **Asignación de columnas** (`ExpenseProposalBuilder.CheckMapping`): puede completar las cabeceras, no contradecirlas. Rechaza omitir o cambiar la divisa, usar saldo o abono como cargo, una columna de cargo no reconocida o invertir el signo. Una cabecera más larga con una palabra de saldo o abono («Saldo contable») cuenta como tal solo aquí: el detector no la reconoce, para no cambiar la vista previa. Por lo mismo, «Cargo/Abono», «Debe/Haber» o «Debit/Credit» no se asignan solas: la asignación enviada o guardada puede usarlas, únicamente como importe con signo. Los cargos son los negativos; si la columna no tiene ninguno en todo el archivo, se rechaza la propuesta entera.
- **Signo en la columna de cargo** (`ChargeColumnSignRule`): la vista previa aplica la regla y guarda el resultado en cada fila (`ChargeSignRefusal`); la propuesta solo lo lee. En la vista previa, una devolución es `RefundOrReversal` con importe positivo, y una fila con signo desconocido, `Ambiguous`. La huella usa el importe antes de ese cambio de signo. Si la columna de cargo tiene importes positivos y negativos, el signo con más filas en todo el archivo, no solo entre las elegidas, es el de los cargos; el otro se rechaza como devolución (`refund`). Con empate no se admite ninguna fila y el mensaje remite a `propose_single_expense`. Los ceros y las celdas ilegibles no cuentan. Con un solo signo, todos son cargos. Si la hoja tiene más filas con contenido que `MaxRowsPerSheet` (`IsTruncated`), no se admite ninguna fila de la columna, tampoco con un solo signo: falta parte del archivo para saber cuál es el de los cargos. Se lee de la celda original, porque la vista previa quita el signo de la columna de cargo. Vale también para una columna de cargo asignada como importe, incluidas las cabeceras con palabra de cargo que el detector no reconoce («Cargo (EUR)», «Débito»), que solo pueden asignarse así. Ahí, con `DebitIsNegative` verdadero, los positivos no se admiten nunca: si son mayoría, no se puede registrar ninguna fila. Con `DebitIsNegative` falso, posible solo si el archivo tiene una columna de abono aparte, los negativos se rechazan siempre como ingreso, también si son mayoría.
- **Fila original** (`CheckStatementRow`): revisa todas las celdas, también las no asignadas, y rechaza traspasos, devoluciones e importes en otra divisa. Las palabras clave son las de la vista previa. Un nombre de divisa que también es una palabra corriente en singular («libra», «corona») solo cuenta junto a un importe. Fuera de las celdas de importe y divisa solo se detectan las divisas de la lista: un concepto con texto normal se admite. No detecta una divisa que solo figure en la cabecera, sobre la tabla o en el formato de Excel.
- **Filas sin fecha:** la vista previa las deja como `Ambiguous` sin mirar el texto; `ExpenseProposalBuilder` comprueba además que no sean traspasos ni devoluciones.
- **Duplicados:** aceptar uno solo cubre los que mostraba la propuesta. Uno nuevo es `conflict`. Si una fila del extracto se registra con otro concepto, el texto del banco (`ReadBankText`: concepto, movimiento y observaciones) se guarda en las notas: sin él, la misma fila no se reconocería al proponerla otra vez. La comparación usa ese mismo texto. Que el concepto ha cambiado se decide solo contra `ProposedConcept`. Un texto solo con números o palabras genéricas (`StopWords`) no se puede comparar; una palabra común que no esté en esa lista, como «domiciliación», hace probable el duplicado entre cargos distintos del mismo importe.
- **Guardado:** todo o nada, fila a fila en una transacción. Si el commit falla, se comprueba con otra conexión; si no se puede saber, `uncertain`.
- **Ventana:** «Aceptar» tiene `Focusable="False"` para que solo responda a un clic. No lo quites. No es modal, para poder consultar Gastos o quitar el permiso. Muestra el texto completo que se guardará, limpiado con `ExpenseText.SingleLine`.
- **Permiso y caducidad:** se leen de `ExpenseRegistrationOptions`, en memoria, y se aplican al momento.
- **Cierre:** `Close()` impide registrar y `DiscardAll` se ejecuta dentro del límite de 2,5 s. La ventana solo impide cerrarse mientras guarda si la cierra el usuario.
- **Auditoría:** sin conceptos, importes, notas ni textos de excepción.

Especificación: `mcp-expense-registration`. Prueba manual: `docs/mcp-server.md`.

## Registro de cobros por MCP

- **Separación:** como en los gastos, el servidor MCP solo recibe `App.PaymentProposals`, que no puede aceptar. El parámetro de `StartAsync` también es opcional: una llamada que lo olvide compila igual y los cobros devuelven `write_unavailable`.
- **Campos desconocidos:** el SDK de MCP ignora los argumentos que no son parámetros de la herramienta. `propose_payment` los rechaza porque revisa la petición original; si añades un parámetro, añádelo también a `ProposalFields`.
- **Mes sin facturas** (`IsMissingInvoices`): lo decide `ExpectedChargeCalculator` y avisa de que los gastos son 0 € solo por falta de facturas repercutibles. No avisa si una factura no cambiaría la cuota: primer mes, porcentaje 0 (como en las plazas de garaje) o un pago parcial que conserva otros gastos.
- **Gastos distintos en un parcial** (`HasExpenseDifference`): avisa si los gastos calculados ahora (`CalculatedExpenseAmount`) no son los guardados, que no cambian. Con cobertura parcial de M-1 es `null`: el 0 que devuelve `ExpectedChargeCalculator` no es un importe calculado.
- **Esquema de los gastos**, también en la ventana y el cierre, con permiso (`PaymentRegistrationOptions`) y archivo de auditoría propios. La caducidad es común: el ajuste `McpExpenseExpiryMinutes` se aplica a los dos.
- **Una sola confirmación pendiente entre gastos y cobros:** los dos coordinadores comparten un `ConfirmationSlot`. Una propuesta caducada no lo ocupa, aunque su almacén aún no la haya marcado; una que se está guardando, sí. Los almacenes lo llaman dentro de su bloqueo y él nunca los llama.
- **Pendiente del mes:** esperado menos crédito de meses anteriores menos cobrado antes, nunca negativo. La deuda de otros meses no lo aumenta: pagarla aquí es un exceso y exige `AllowExcess`. Si el cobro cubre lo pendiente, el mes queda `Paid`; si no, `Partial`.
- **Registro existente:** uno parcial conserva sus importes esperados, aunque lo cobrado sea 0. Uno pendiente o atrasado de versiones antiguas los recalcula. `PaymentStatus` ya no nombra esos valores ni el de exento (0, 3 y 4). El 3 y el 4 pueden seguir en la base; el 0 se admite por prudencia, porque una migración los borra. Siempre hace falta un contrato que cubra el mes.
- **Un pago por inquilino y mes en todas las viviendas:** lo impone el índice único. Por eso se rechaza si el de ese mes está en otra vivienda.
- **Cobertura parcial de M-1:** se rechaza y se remite a la aplicación, salvo que el registro conserve sus importes.
- **Al aceptar** se repite la misma evaluación (`PaymentProposalBuilder.Evaluate`) dentro de la transacción y se compara entera con lo mostrado. Un cambio en las fechas, los importes, la unidad, los porcentajes o las prórrogas de los contratos que cubren el mes es conflicto aunque la cuota no varíe; en la fianza o el día de pago, no. Un cambio en las facturas es conflicto si cambia la cuota, el aviso de mes sin facturas o, en un parcial, los gastos calculados ahora. Lo que se añada a `PaymentProposalDetails` entra solo en la huella y en la comparación.
- **Commit con error:** si el registro no está ni como antes ni como debía quedar, el resultado es `uncertain`.

## Ajustes y pruebas

- `SaveCurrentSettings` crea un `AppSettings` nuevo. Todo ajuste nuevo debe añadirse ahí o se pierde.
- Los errores al leer o guardar ajustes se ignoran a propósito: se usan los valores por defecto.
- `TENANTMANAGER_DB_PATH` cambia la base, pero `settings.json` sigue siendo el real.
- `SettingsPersistence.SettingsFilePath` es estática. Las pruebas que la leen o cambian van en la colección `SettingsFile`, que no se ejecuta en paralelo.
- `scripts/create-fictitious-mcp-db.py` declara las migraciones que incluye su esquema. Al añadir una, actualiza el script y su prueba.

## Plataformas y publicación

- **macOS en desarrollo:** usa `run-mac.sh`. Con `dotnet run` no funcionan las notificaciones, que necesitan un paquete con identificador.
- **Notificaciones:** `MacNotifier.m` en macOS, `notify-send` en Linux y PowerShell en Windows. Sin librerías, con 12 horas entre avisos.
- **Instaladores:** PKG en macOS, cuyo `postinstall` quita la cuarentena, y MSI con WiX en Windows, que necesita `IncludeNativeLibrariesForSelfExtract` para SQLite.
- **Versión:** debe coincidir en `TenantManager.App.csproj`, `TenantManager.Mcp.csproj`, `assets/Info.plist`, `bundle-mac.sh` y `Package.wxs`.

## Pendiente conocido

- `PaymentStatusLocalizerConverter.cs` no se usa y se puede borrar.