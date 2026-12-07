# Especificación Técnica (Hard-Spec): Integridad de Lectura del Panel de Control (Issue #4)

## 1. Contexto y Problema
El Panel de Control (`DashboardViewModel.Refresh(int propertyId)`) es una vista de consulta y resumen financiero. Anteriormente contenía un bloque de auto-reparación silenciosa que, al detectar cualquier pago persistido con `Status == PaymentStatus.Paid`, `PaidAmount == 0` y `ExpectedAmount > 0`, sobrescribía en base de datos `PaidAmount = ExpectedAmount`, asignaba `PaidDate = DateTime.Today` si era `null` y ejecutaba `_db.SaveChanges()`.

Esto provocaba:
1. Mutaciones silenciosas de base de datos durante una operación de lectura/refresco.
2. Ingresos fantasma en `CollectedIncome` y corrupción del saldo acumulado del inquilino (por ejemplo, si una cuota quedaba cubierta por saldo a favor previo con `PaidAmount = 0`).
3. Pérdida del `PaidDate` original (`null`) o del importe realmente guardado.

## 2. Reglas Aprobadas (Implementadas en Issue #4)

### R1 — `DashboardViewModel.Refresh` es estrictamente de solo lectura sobre `MonthlyPayments`
- `DashboardViewModel.Refresh(int propertyId)` **NO DEBE** ejecutar `Update`, `Add`, `Remove` ni `SaveChanges` sobre `_db.MonthlyPayments` (ni sobre ninguna otra tabla de pagos).
- Refrescar el panel una o múltiples veces debe dejar intactos todos los registros persistidos en `MonthlyPayments`.

### R2 — Preservación de `PaidAmount = 0` y `PaidDate` en registros `Paid`
- Si existe un `MonthlyPayment` guardado con `Status == PaymentStatus.Paid` y `PaidAmount == 0` (con `ExpectedAmount > 0`), tras refrescar el panel:
  - El registro en base de datos mantiene exactamente `PaidAmount == 0` y su `PaidDate` original (incluido `null` si así estaba guardado).
  - `ExpectedIncome` incluye `ExpectedAmount` del mes en curso.
  - `CollectedIncome` suma `PaidAmount` real (`0` para ese registro), sin fabricar ingresos.
  - `PaidPaymentsCount` contabiliza el registro como `Paid`.
  - El saldo del inquilino calculado por `TenantBalanceCalculator` / `MonthlyPaymentListViewModel.GetTenantBalance` permanece coherente (p. ej., un saldo a favor previo de `+400` menos una cuota de `320` con `PaidAmount = 0` resulta en `+80`).

### R3 — Sin migración ni alteración retroactiva
- Eliminar la auto-reparación silenciosa no modifica, recalcula ni migra registros históricos ya guardados en la base de datos.
- La eliminación de escrituras no solicitadas no acredita por sí sola que datos históricos previos a esta corrección sean correctos.

### R4 — Aislamiento de notificaciones nativas en entornos sin aplicación UI
- La programación de notificaciones de escritorio en `DashboardViewModel.Refresh` solo debe ejecutarse cuando `Avalonia.Application.Current != null`, evitando efectos secundarios en pruebas automatizadas headless.

## 3. Decisiones Pendientes (NO Aprobadas en Issue #4)
1. **Representación de cuotas 100% cubiertas por saldo a favor:** sigue pendiente de decisión de negocio cómo debe representarse y validarse en el formulario de guardado de pagos una cuota completamente cubierta por crédito previo (p. ej., `Status = Paid` con `PaidAmount = 0.00`, advertencia explícita al guardar, o estado/marca específica). Esta entrega no impone ni da por aprobada ninguna convención en el formulario.

## 4. Archivos Afectados
- `src/TenantManager.App/ViewModels/DashboardViewModel.cs`
- `tests/TenantManager.Tests/DashboardAndVariableExpenseTests.cs`
