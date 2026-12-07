# Especificación Técnica (Hard-Spec): Excepciones de Gastos por Categoría

## 1. Definición del Problema
Actualmente, el sistema calcula los gastos variables imputables al inquilino basándose en un único campo `VariableExpensePercentage` situado en el `RentalContract`. Este enfoque monolítico es insuficiente para escenarios reales donde distintos servicios (Luz, Agua, Internet) requieren reglas de reparto diferenciadas para un mismo contrato.

## 2. Solución Arquitectónica
Se implementará un modelo de **Excepciones (Overrides)**. El `VariableExpensePercentage` seguirá funcionando como el porcentaje por defecto. Se introducirá una nueva entidad relacional `ContractExpensePercentageOverride` que asociará un `RentalContract` con una `ExpenseCategory` específica, asignándole un porcentaje particular (ej. 30%).

## 3. Modelo de Dominio (Entity Framework Core)

### 3.1. Entidad `ContractExpensePercentageOverride`
```csharp
namespace TenantManager.App.Domain;

public class ContractExpensePercentageOverride
{
    public int Id { get; set; }
    public int RentalContractId { get; set; }
    public int CategoryId { get; set; }
    public decimal Percentage { get; set; }

    public RentalContract? RentalContract { get; set; }
    public ExpenseCategory? Category { get; set; }
}
```

### 3.2. Modificaciones en `RentalContract`
Se añadirá una propiedad de navegación:
```csharp
public ICollection<ContractExpensePercentageOverride> ExpenseOverrides { get; set; } = new List<ContractExpensePercentageOverride>();
```

### 3.3. Configuración en `AppDbContext`
Se deberá configurar la nueva entidad como un `DbSet` y configurar el mapeo relacional:
```csharp
public DbSet<ContractExpensePercentageOverride> ContractExpensePercentageOverrides { get; set; }

// En OnModelCreating:
modelBuilder.Entity<ContractExpensePercentageOverride>()
    .HasOne(o => o.RentalContract)
    .WithMany(c => c.ExpenseOverrides)
    .HasForeignKey(o => o.RentalContractId)
    .OnDelete(DeleteBehavior.Cascade);

modelBuilder.Entity<ContractExpensePercentageOverride>()
    .HasOne(o => o.Category)
    .WithMany()
    .HasForeignKey(o => o.CategoryId)
    .OnDelete(DeleteBehavior.Restrict);
```

## 4. Lógica de Cálculo de Cuotas (Capa de Vista-Modelo y Core)
Durante la carga de facturas imputables y el cálculo de la porción del inquilino tanto en `MonthlyPaymentListViewModel` (Pagos) como en `DashboardViewModel` (Panel), `ChargeExplanationService` y `SemanticDomainResolver`:
- Toda consulta de `RentalContracts` usada para calcular pagos pendientes **DEBE** cargar `.Include(c => c.ExpenseOverrides)`, garantizando paridad exacta entre Core, Pagos, Panel, Explicación y Asistente incluso tras `_db.ChangeTracker.Clear()`.
- **Selección del mes de gastos (Regla P-016, 07-12-2026):** solo se consideran facturas del inmueble actual (`i.PropertyId == propertyId`) pertenecientes a categorías repercutibles (`IsChargeable == true`) registradas en el **mes operativo `M`** (`i.Year == year && i.Month == month`), **sin** desplazar automáticamente a `M - 1`. El año/mes registrado en `ExpenseInvoice` es el mes operativo de gasto (no acredita periodo de consumo, fecha de emisión ni fecha de pago bancario).
- Por cada factura imputable del mes operativo `M`, se obtendrá su `CategoryId`.
- Se buscará en la colección `ExpenseOverrides` del contrato base si existe una entrada para dicho `CategoryId`.
- Si existe (incluido `0%`), el porcentaje a aplicar sobre la factura será `override.Percentage`.
- Si no existe, el porcentaje a aplicar será el `VariableExpensePercentage` del contrato o prórroga activa en el mes `M`.

### 4.1. Regla de Cobertura Contractual en `M` y Protección en `M - 1` (Issue #2 y P-016)
Aunque las facturas se seleccionan del mes operativo `M` (donde el propietario registra habitualmente gastos de consumos anteriores), debe distinguirse estrictamente entre:
- **Cobertura contractual en `M`:** determina si existe una cuota pendiente para el mes `M`. Si ni el contrato base ni ninguna prórroga cubren al menos un día de `M`, **NO** debe generarse cuota pendiente para `M` ni en Pagos ni en Panel (eliminando cuotas fantasma en meses de hueco).
- **Cobertura contractual en `M - 1` (protección contra repercusión indebida):** evaluada mediante `ContractCoverageEvaluator` (`TenantManager.Core/Services/Payments/ContractCoverageEvaluator.cs`) contando los días naturales únicos cubiertos en `M - 1` (meses de 28, 29, 30 y 31 días, incluido el salto de año enero → diciembre) por la unión del contrato base y todas sus prórrogas (consecutivas, encadenadas o contiguas):
  1. **Cobertura completa en `M - 1` (`Full`: todos los días de `M - 1` cubiertos):** se proponen automáticamente los gastos variables repercutibles registrados en el mes operativo `M` (`RequiresExpenseReview = false`). Aplica a meses 2+ de contratos continuos, primera mensualidad de prórrogas consecutivas y prórrogas encadenadas sin hueco.
  2. **Cobertura parcial en `M - 1` (`Partial`: al menos 1 día cubierto pero menos que el total de días de `M - 1`):** **NO** se trata automáticamente como mes completo ni se prorratea (ya que no constan fechas de consumo ni se prueba ocupación física real).
     - En `ComputedPendingPayment`, `ExpectedExpenseAmount` queda en `0.00` (no definitivo), `RequiresExpenseReview = true`, `ReferenceFullMonthExpenseAmount` expone el importe orientativo calculado sobre las facturas repercutibles registradas en `M` y `ExpenseReviewNotice` muestra un aviso visible tanto en **Pagos** como en **Panel**.
     - Al abrir el formulario de registro de cobro (`StartRegisterPending`), se muestra un aviso visible con los días de cobertura contractual en `M - 1` y el importe orientativo de referencia, y **se bloquea el guardado (`SavePayment` / `CanSavePayment == false`) hasta que el usuario confirme explícitamente la revisión (`IsExpenseReviewConfirmed == true`)**, evitando persistir silenciosamente `0.00` o un importe completo sin revisar.
  3. **Sin cobertura en `M - 1` (`None`: 0 días cubiertos en `M - 1`):** no se proponen gastos variables automáticamente (`ExpectedExpenseAmount = 0.00`, `RequiresExpenseReview = false`). Aplica al primer mes de una estancia nueva y a la primera mensualidad de una prórroga tras un hueco completo de uno o más meses.
- **Limitación semántica explícita:** el mes operativo `M` de la factura no acredita periodo de consumo, emisión ni pago bancario, y la cobertura contractual no prueba ocupación física efectiva. Por ello se conserva siempre la edición manual.
- **Contratos y prórrogas con gastos fijos (`ExpensePaymentType.Fixed`):** siguen aplicando `FixedExpenseAmount` desde el primer mes (`RequiresExpenseReview = false`), sin generar cuotas en meses de hueco sin cobertura en `M`.
- **Pagos históricos ya guardados:** no se modifican ni recalculan.

## 5. Interfaz de Usuario (Avalonia)
### 5.1. Vista `ContractsView.axaml`
Se añadirá una sección de "Excepciones de Gastos" dentro del formulario de edición del contrato, conteniendo:
- Un listado dinámico de las excepciones actuales.
- Una interfaz (combo box para categoría y numeric up-down para el porcentaje) para añadir nuevas excepciones.

### 5.2. `ContractsViewModel.cs` (`ContractListViewModel.cs`)
- Propiedades reactivas para gestionar la nueva excepción en borrador.
- Comando `AddExpenseOverrideCommand` que inserta un nuevo objeto a la colección en memoria.
- Comando `RemoveExpenseOverrideCommand` que lo elimina.
- **Persistencia en creación y edición (Issue #6):** `SaveContract()` persiste íntegramente `EditExpenseOverrides` tanto al **crear un nuevo contrato `Variable`** (`_editingContract == null`) como al editar uno existente. Si el contrato es `Fixed` o de plaza de garaje (`IsGarageContract == true`), no persiste ninguna excepción.

### 5.3. Aviso y confirmación en `PaymentsView.axaml` y `DashboardView.axaml`
- Las tarjetas de pagos pendientes en `PaymentsView` y las filas de `DashboardView` muestran un aviso visible cuando `RequiresExpenseReview == true`.
- En el formulario de registro de pago de `PaymentsView`, cuando `RequiresExpenseReview == true`, se muestra un banner de advertencia con una casilla de confirmación explícita (`IsExpenseReviewConfirmed`) que habilita el botón de guardar (`CanSavePayment`).

### 5.4. Centralización en `TenantManager.Core` y Redondeo por Línea (Issue #5 y P-016 — 07-12-2026)
- El servicio puro `ExpectedChargeCalculator` (`TenantManager.Core/Services/Payments/ExpectedChargeCalculator.cs`, sin dependencias Avalonia) centraliza el cálculo determinista de renta esperada, gasto fijo/variable (seleccionando facturas del mes operativo `M`), metadatos de cobertura en `M`/`M - 1` (`ContractCoverageEvaluator`), desglose por factura (`ExpectedExpenseLine`) y aplicación de `ExpenseOverrides`.
- **Consumidores unificados:** `MonthlyPaymentListViewModel`, `DashboardViewModel`, `ChargeExplanationService` y `SemanticQueryExecutor` / `SemanticDomainResolver` (cargando `.Include(c => c.ExpenseOverrides)` y omitiendo meses de hueco sin cobertura en `M`).
- **Normalización de fechas:** las comparaciones de fechas de contratos y prórrogas usan `.Date` (`DateOnly`), evitando desfases por zona horaria/offset en fechas legadas de SQLite.
- **Sin residuos de `FixedExpenseAmount`:** cuando `ExpensePaymentType == Variable`, no se suma ningún valor residual de `FixedExpenseAmount`.
- **Política de redondeo aprobada (07-12-2026):**
  - Para cada factura repercutible registrada en el mes operativo `M`, se calcula su parte atribuida (`rawShare = invoice.Amount * (pctToApply / 100m)`), se redondea cada línea a 2 decimales de forma **simétrica alejándose de cero en empates** (`Math.Round(rawShare, 2, MidpointRounding.AwayFromZero)`: `10,345 → 10,35` y `−10,345 → −10,35`, de modo que un gasto y un abono exactamente opuestos se compensan a `0,00 €`), y se suman las líneas redondeadas (`ExpenseLines.Sum(l => l.RoundedShare)`).
  - Ejemplo de referencia: `10,344 + 3,344` produce `10,34 + 3,34 = 13,68 €` (no `13,69 €`). El total coincide siempre exactamente con la suma del desglose `ExpenseLines` en Pagos, Panel, Explicación y Asistente IA.
  - **Alcance sobre devoluciones y presentación UI:** esta decisión define la regla matemática de redondeo simétrico por línea; **no** autoriza por sí misma habilitar facturas negativas en la interfaz (`ExpensesView` conserva `Minimum="0"`) ni define el flujo completo de negocio para devoluciones/abonos.
- **Sin migración ni recálculo retroactivo:** los pagos históricos ya persistidos en SQLite no se modifican ni recalculan.

## 6. Migraciones
El despliegue exigirá una migración `AddContractExpenseOverrides` para crear la tabla de relación. No será necesaria la migración de datos existentes, pues el sistema automáticamente operará con el porcentaje base al carecer de overrides. La evaluación de cobertura en `M` y `M - 1`, `ExpectedChargeCalculator` y la selección del mes operativo `M` (P-016) no requieren migraciones de esquema.

## 7. Decisiones Pendientes (NO Aprobadas)
1. **Habilitación UI y flujo de negocio para facturas negativas / devoluciones:** aunque el redondeo matemático simétrico (`AwayFromZero`) está aprobado, la entrada de facturas negativas en la UI (`ExpensesView`) y el tratamiento completo de devoluciones siguen fuera de alcance / sin definir.
2. **Cifra sugerida alternativa en cobertura parcial:** actualmente se parte de `0.00` en `EditExpectedExpenseAmount` mostrando el importe completo calculado sobre las facturas de `M` (ya redondeado por línea) solo como referencia informativa en el aviso y exigiendo confirmación explícita antes de guardar.
3. **Fechas de consumo en facturas (`ExpenseInvoice`) y ocupación real:** el modelo actual no almacena `ConsumptionStartDate`/`ConsumptionEndDate` ni fechas de entrega de llaves; cualquier ajuste por facturas bimensuales o desfasadas sigue realizándose mediante edición manual.
