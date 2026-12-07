Feature: Explicación determinista de una cuota de alquiler (Issue #7)
  Como propietario que gestiona pagos en TenantManager
  Quiero consultar desde Pagos una explicación clara y determinista de cualquier cuota pendiente o histórica sin necesidad de LM Studio
  Para verificar renta, facturas, porcentajes/excepciones, redondeo, cobertura y saldos con total trazabilidad

  Scenario: Explicar una cuota pendiente variable con excepciones, redondeo por factura y exclusión de categoría no repercutible y mes anterior
    Given una vivienda con contrato Variable (30% base, Internet 33.33% override) y renta 310.00
    And facturas registradas en el mes operativo M (diciembre): Electricidad 174.77 (repercutible), Internet 10.00 (repercutible) e IBI 200.00 (no repercutible)
    And una factura de Electricidad de 159.54 registrada en el mes anterior M-1 (noviembre)
    When se solicita la explicación de la cuota pendiente del mes M (diciembre)
    Then muestra renta 310.00, líneas redondeadas 52.43 + 3.33 = 55.76, excluye IBI y excluye la factura de noviembre (159.54)
    And el subtotal es 365.76 coincidiendo exactamente con ExpectedChargeCalculator, Pagos, Panel y Asistente IA

  Scenario: Explicar una cuota pendiente con crédito a favor superior a la cuota
    Given un inquilino con saldo previo de +400.00 y cuota de 320.00 en el mes M
    When se solicita la explicación de la cuota pendiente del mes M
    Then muestra saldo previo +400.00, crédito utilizado 320.00, crédito restante 80.00 y sugerido 0.00

  Scenario: Explicar una cuota pendiente con cobertura parcial en M-1 o hueco sin cobertura
    Given un inquilino con cobertura parcial 15/30 días en M-1 y factura repercutible registrada en el mes operativo M
    When se solicita la explicación de la cuota del mes M
    Then muestra el aviso de cobertura parcial 15/30 días, la referencia orientativa sin prorratear y la necesidad de revisión manual
    And para un inquilino con hueco completo en M-1 explica que los gastos son 0.00 por ausencia de cobertura en M-1

  Scenario: Explicar un pago histórico muestra los importes guardados por defecto y ofrece recálculo actual solo bajo acción explícita
    Given un pago histórico guardado para el mes M con ExpectedRent 320.00, ExpectedExpense 10.00 y PaidAmount 330.00
    When el usuario solicita la explicación del pago histórico
    Then muestra los importes realmente guardados y aclara que el desglose histórico por factura no está almacenado
    And no muestra recálculo actual hasta que el usuario pulsa "Comparar con recálculo actual"
    And en ningún caso se modifica ni sobrescribe el registro en la base de datos

  Scenario: Aislamiento por vivienda, ausencia de facturas o contrato y límites epistémicos
    Given un inquilino que pertenece a otra vivienda o un periodo sin contrato activo ni facturas registradas en el mes operativo M
    When se solicita la explicación de la cuota
    Then no expone datos de otra vivienda, no inventa obligaciones ni confunde ausencia de facturas con consumo cero
    And incluye los avisos de que el mes de factura es mes operativo de registro (no acredita consumo, emisión ni pago bancario), la cobertura contractual no prueba ocupación real y no hay verificación bancaria
