# Especificación Técnica (Hard-Spec): Explicación Determinista de una Cuota (Issue #7)

## 1. Objetivo y Alcance
Proporcionar una explicación determinista y de solo lectura de cómo se calcula una cuota mensual de alquiler para una combinación inequívoca de `(PropertyId, TenantId, Year, Month)`, accesible directamente desde la vista de **Pagos** sin necesidad de LM Studio ni de ningún modelo de lenguaje.

- **Fase actual (P-015):** servicios puros en `TenantManager.Core` (`ChargeExplanationService` y `ChargeExplanationFormatter`) y acceso offline en `MonthlyPaymentListViewModel` / `PaymentsView.axaml`.
- **Fuera de alcance en esta fase:** integración conversacional con LLM local (fase posterior), MCP, acciones de escritura/edición sobre la base de datos o verificación bancaria.

## 2. Arquitectura en `TenantManager.Core` (Sin Dependencias UI)

### 2.1. `ChargeExplanationService` (`src/TenantManager.Core/Services/Payments/ChargeExplanationService.cs`)
- **Reutilización estricta (sin duplicar reglas):**
  - Delega el cálculo de renta, gastos fijos/variables (seleccionando facturas repercutibles registradas en el mes operativo `M`, sin desplazar a `M - 1`, conforme a P-016), excepciones por categoría (`ExpenseOverrides`), redondeo simétrico por línea (`MidpointRounding.AwayFromZero`) y cobertura contractual `M`/`M - 1` (`Full`, `Partial`, `None`) directamente en `ExpectedChargeCalculator` y `ContractCoverageEvaluator`.
  - Delega el saldo previo por periodo de devengo estrictamente anterior `(Year, Month) < (targetYear, targetMonth)` (excluyendo el propio pago) y el desglose (`Subtotal`, `CreditAppliedAmount`, `RemainingCreditAmount`, `SuggestedPaidAmount`) directamente en `TenantBalanceCalculator`.
- **Solo lectura y aislamiento:** `ExplainFromDb(AppDbContext, ...)` consulta exclusivamente con `.AsNoTracking()` filtrado por `PropertyId`. Nunca llama a `Add`, `Update`, `Remove` ni `SaveChanges`.
- **Pago pendiente vs. pago histórico guardado:**
  - **Cuota pendiente (sin `MonthlyPayment` persistido para `(tenantId, year, month)`):** incluye automáticamente el cálculo determinista actual (`Recalculated`), con renta, líneas por factura registradas en `M` (`ChargeExplanationExpenseLine`: importe factura, categoría, `%` aplicado y si procede de override o porcentaje base, importe bruto y redondeado), facturas no repercutibles de `M` excluidas (`ExcludedExpenseLine`), subtotal, saldo previo, crédito aplicado/restante y cuantía sugerida `>= 0,00`.
  - **Pago histórico guardado (existe `MonthlyPayment` persistido):**
    - Por defecto (`includeCurrentRecalculation = false`), muestra **únicamente** los importes realmente guardados (`PersistedPayment`: `ExpectedRentAmount`, `ExpectedExpenseAmount`, `PaidAmount`, `Status`, `PaidDate`, `Notes`) y el saldo previo de referencia por devengo `< (Year, Month)`. Indica explícitamente que el desglose histórico por factura no se almacena en `MonthlyPayments` y no lo reconstruye como un hecho histórico.
    - Solo mediante acción explícita (`includeCurrentRecalculation = true`, botón *«Comparar con recálculo actual»*) añade la sección separada `Recalculated`, etiquetada inequívocamente como recálculo orientativo con reglas/datos actuales y nunca como cobro histórico real.

### 2.2. Límites Epistémicos y Casos Especiales
- **Selección de facturas en el mes operativo `M` (P-016):** las facturas repercutibles y excluidas se toman del mes `M` (`Year == year && Month == month`), sin desplazarlas a `M - 1`. Las facturas registradas en `M - 1` no se incluyen en la cuota de `M`.
- **Cobertura parcial en `M - 1`:** mantiene la protección de revisión manual; muestra aviso con días cubiertos (`X/Y`) y referencia orientativa calculada sobre las facturas de `M` sin prorratear ni darlo como definitivo.
- **Sin cobertura en `M - 1` (primer mes o hueco completo):** explica que los gastos variables propuestos son `0,00` por ausencia de cobertura contractual en el mes previo.
- **Sin facturas repercutibles en `M`:** distingue explícitamente *«no hay facturas repercutibles registradas en el mes operativo `M`»* de un consumo real cero.
- **Sin contrato/prórroga activa en `M`:** indica que no existe contrato vigente en ese periodo sin inventar renta ni gastos.
- **Aislamiento multi-vivienda:** si `tenantId` no pertenece a `propertyId`, no expone datos de otra vivienda.
- **Avisos explícitos:** recuerda que el año/mes de cada factura es el mes operativo de registro (no acredita periodo de consumo, fecha de emisión ni fecha de pago bancario), que la cobertura contractual no prueba ocupación física real y que no existe verificación de transferencias bancarias.

### 2.3. `ChargeExplanationFormatter` (`src/TenantManager.Core/Services/Payments/ChargeExplanationFormatter.cs`)
- Formatea `ChargeExplanationResult` en texto estructurado determinista bilingüe (`es`/`en`), garantizando que todas las cifras coinciden al céntimo con `ExpectedChargeCalculator` y `TenantBalanceCalculator`.

## 3. Interfaz en Pagos (Offline, sin LM Studio)
- **`MonthlyPaymentListViewModel`:** comandos `ExplainPendingCommand`, `ExplainHistoricalPaymentCommand`, `CompareWithCurrentRecalculationCommand` y `CloseExplanationCommand`; propiedades `IsShowingExplanation`, `ExplanationTitle`, `ExplanationText`, `CanCompareWithCurrentRecalculation`. No altera `IsEditing`, `RequiresExpenseReview` ni `IsExpenseReviewConfirmed`.
- **`PaymentsView.axaml`:** botón *"Explicar"* en tarjetas de pagos pendientes y en filas del historial de pagos, abriendo un panel/diálogo modal de solo lectura con botón opt-in *"Comparar con recálculo actual"* (solo visible para pagos históricos cuando aún no se ha solicitado) y botón *"Cerrar"*.

## 4. Decisiones Pendientes / Fase Posterior
- Integración conversacional en `AssistantView` / `SemanticQueryCatalog` con modelo local (fase 2, opcional).
- Persistencia histórica de líneas por factura en `MonthlyPayments` (requeriría migración de esquema; no solicitada).
