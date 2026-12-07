Feature: Integridad de lectura de pagos en el Panel de Control (Issue #4)
  Como propietario que consulta el Panel de Control
  Quiero que refrescar el panel sea una operación de solo lectura
  Para que nunca sobrescriba silenciosamente importes cobrados ni fechas guardadas en la base de datos

  Scenario: Refrescar el panel preserva un pago Paid con PaidAmount cero y PaidDate nulo
    Given que existe una vivienda y un inquilino con un pago en el mes actual
    And el pago tiene Status "Paid", ExpectedRentAmount 320.00, ExpectedExpenseAmount 0.00, PaidAmount 0.00 y PaidDate nulo
    When se ejecuta DashboardViewModel.Refresh repetidamente para esa vivienda
    Then el registro en la base de datos mantiene PaidAmount 0.00
    And el registro en la base de datos mantiene PaidDate nulo
    And ExpectedIncome refleja 320.00
    And CollectedIncome refleja 0.00
    And PaidPaymentsCount es 1

  Scenario: Refrescar el panel no corrompe el saldo acumulado cuando existe crédito previo
    Given que el inquilino tiene un pago previo con sobrepago de +400.00
    And el mes actual está guardado con Status "Paid", ExpectedRentAmount 320.00, ExpectedExpenseAmount 0.00 y PaidAmount 0.00
    When se refresca el Panel de Control varias veces
    Then el pago del mes actual conserva PaidAmount 0.00 en la base de datos
    And el saldo calculado del inquilino sigue siendo +80.00

  Scenario: Refrescar el panel preserva pagos parciales y fechas registradas sin alterarlos
    Given que existen pagos "Partial" y "Paid" con fechas e importes concretos
    When se ejecuta DashboardViewModel.Refresh
    Then ningún pago guardado en la base de datos cambia su PaidAmount, PaidDate ni Status
