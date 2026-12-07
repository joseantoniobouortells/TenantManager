Feature: Excepciones de Gastos por Categoría
  Como administrador del sistema (arrendador)
  Quiero poder definir porcentajes específicos para diferentes categorías de gastos dentro de un mismo contrato
  Para poder repartir consumos (luz, agua, internet) de manera no simétrica entre los inquilinos según sus condiciones pactadas

  Background:
    Given que existe una categoría de gasto "Luz" con Id 1 y es imputable
    And que existe una categoría de gasto "Agua" con Id 2 y es imputable
    And que el inquilino "Pepe Masanet" tiene un contrato activo

  Scenario: Cálculo de gastos sin excepciones usa el porcentaje por defecto
    Given que el contrato de Pepe tiene un VariableExpensePercentage de "33.33"
    And el contrato no tiene excepciones configuradas
    And existe una factura de "Luz" de 100€
    And existe una factura de "Agua" de 60€
    When el sistema calcula los gastos pendientes para el mes actual
    Then el gasto calculado para la factura de Luz debe ser 33.33€
    And el gasto calculado para la factura de Agua debe ser 20€
    And el total de gastos a cobrar debe ser 53.33€

  Scenario: Cálculo de gastos con excepciones respeta el override por categoría
    Given que el contrato de Pepe tiene un VariableExpensePercentage de "33.33"
    And el contrato tiene una excepción para la categoría "Luz" con un porcentaje de "30.00"
    And existe una factura de "Luz" de 100€
    And existe una factura de "Agua" de 60€
    When el sistema calcula los gastos pendientes para el mes actual
    Then el gasto calculado para la factura de Luz debe ser 30€
    And el gasto calculado para la factura de Agua debe ser 20€
    And el total de gastos a cobrar debe ser 50.00€

  Scenario: Añadir una excepción en la vista de edición de contratos
    Given que estoy editando el contrato de Pepe
    When selecciono la categoría "Internet" del selector de excepciones
    And introduzco el porcentaje "50"
    And pulso en "Añadir Excepción"
    Then la tabla de excepciones muestra "Internet: 50%"
    And al pulsar "Guardar Contrato", la excepción se inserta en la base de datos vinculada a dicho contrato

  Scenario: Paridad entre Pagos y Panel con excepciones (incluido 0%), categoría no repercutible y aislamiento de vivienda
    Given que un contrato variable tiene porcentaje base 33.33%
    And tiene excepciones de 50% para "Luz" (repercutible) y 0% para "Internet" (repercutible)
    And existen facturas registradas en el mes operativo M en la vivienda actual de 100.00 en "Luz", 40.00 en "Internet" y 200.00 en "IBI" (no repercutible)
    And existe una factura de 300.00 en "Luz" perteneciente a otra vivienda
    When se calculan los pagos pendientes en MonthlyPaymentListViewModel y DashboardViewModel
    Then ambos calculan exactamente 50.00 en gastos variables pendientes

  Scenario: Primer mes de contrato nuevo devuelve 0.00 en gastos variables y primera mensualidad de prórroga consecutiva aplica las facturas del mes operativo M
    Given que existe un contrato variable al 50% del 1 de enero al 30 de noviembre con meses 1 a 11 pagados
    And existe una prórroga consecutiva variable al 50% del 1 de diciembre al 31 de mayo
    And existe una factura repercutible de 111.52 registrada en diciembre
    When se calculan los pagos pendientes para diciembre en Pagos y Panel
    Then ambos calculan 55.76 en gastos variables para la primera mensualidad de la prórroga
    And para un contrato nuevo que empieza en diciembre sin estancia previa ambos calculan 0.00 en gastos variables

  Scenario: Contrato o prórroga con gastos fijos aplica la cuota fija desde el primer mes
    Given que existe un contrato o prórroga con ExpensePaymentType "Fixed" y FixedExpenseAmount 65.00
    When se calculan los pagos pendientes en su primer mes
    Then tanto Pagos como Panel calculan 65.00 en gastos esperados

  Scenario: Prórroga tras hueco de meses completos no propone gastos variables ni genera cuotas fantasma en Panel
    Given que existe un contrato base variable pagado hasta M-4 y una prórroga variable que comienza en M (hueco completo en M-3, M-2 y M-1)
    And existen facturas repercutibles registradas en M-3, M-2, M-1 y M
    When se calculan los pagos pendientes en Pagos y Panel
    Then ninguno genera cuotas pendientes para los meses del hueco M-3, M-2 ni M-1
    And para la mensualidad M ambos proponen 0.00 en gastos variables sin exigir revisión por cobertura parcial

  Scenario: Cobertura contractual parcial en M-1 exige aviso y confirmación manual antes de guardar
    Given que un contrato base termina el día 15 de M-1 y su prórroga variable comienza el día 1 de M
    And existe una factura repercutible de 100.00 registrada en el mes operativo M con porcentaje 50%
    When se calculan los pagos pendientes en Pagos y Panel
    Then ambos marcan la cuota de M con RequiresExpenseReview verdadero, ExpectedExpenseAmount 0.00 y ReferenceFullMonthExpenseAmount 50.00
    And al abrir el cobro en MonthlyPaymentListViewModel no se permite guardar hasta que IsExpenseReviewConfirmed sea verdadero
    And tras revisar el importe manualmente y confirmar IsExpenseReviewConfirmed el pago se guarda con el importe elegido por el usuario

  Scenario: Prórrogas encadenadas consecutivas y cruce de año nuevo evalúan correctamente todos los días de M-1 usando facturas registradas en M
    Given que existen prórrogas encadenadas que cubren todos los días de diciembre del año anterior (31/31) o febrero (28/28 o 29/29)
    And existen facturas repercutibles registradas en el mes operativo M (excluyendo las de M-1)
    When se calcula la cuota del mes M
    Then la cobertura de M-1 se evalúa como Full y se proponen los gastos variables registrados en el mes operativo M

  Scenario: Crear un nuevo contrato Variable persiste las excepciones configuradas (Issue #6)
    Given que estoy creando un contrato nuevo de tipo Variable con porcentaje base 33.33%
    When añado excepciones de 50% para "Luz" y 0% para "Internet"
    And pulso "Guardar Contrato"
    Then ambas excepciones quedan persistidas en ContractExpensePercentageOverrides vinculadas al nuevo contrato
    And si el contrato nuevo es de tipo Fixed o de garaje no se persiste ninguna excepción

  Scenario: Paridad de cálculo centralizado entre Core, Pagos, Panel, Explicación y Asistente IA (Issue #5 y P-016)
    Given que existe un contrato Variable con excepciones, valor residual en FixedExpenseAmount y facturas registradas en el mes operativo M
    When se consultan las cuotas pendientes en ExpectedChargeCalculator, MonthlyPaymentListViewModel, DashboardViewModel, ChargeExplanationService y SemanticQueryExecutor
    Then todos devuelven exactamente el mismo importe esperado sin sumar el FixedExpenseAmount residual, excluyendo facturas de M-1 y respetando la cobertura de M y M-1

  Scenario: Redondeo simétrico por línea a dos decimales alejándose de cero y compensación gasto/abono
    Given un contrato Variable cuyas dos facturas repercutibles registradas en el mes operativo M generan partes brutas de 10.344 y 3.344
    When se calcula el gasto esperado en Core, Pagos, Panel y Asistente IA
    Then cada línea se redondea individualmente a 10.34 y 3.34
    And el total coincide exactamente con el desglose: 13.68 (no 13.69)
    And una línea con parte bruta 10.345 se redondea a 10.35 y su opuesta -10.345 se redondea a -10.35, compensándose a 0.00
