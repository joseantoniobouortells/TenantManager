using System;
using System.Globalization;
using System.Text;
using TenantManager.App.Domain;

namespace TenantManager.Core.Services.Payments;

/// <summary>
/// Deterministic formatter for <see cref="ChargeExplanationResult"/> with zero LLM or UI dependencies.
/// </summary>
public static class ChargeExplanationFormatter
{
    public static string Format(ChargeExplanationResult result, bool isSpanish = true)
    {
        ArgumentNullException.ThrowIfNull(result);

        var culture = isSpanish ? CultureInfo.GetCultureInfo("es-ES") : CultureInfo.InvariantCulture;
        string Fmt(decimal amount) => amount.ToString("0.00", culture) + " €";
        string FmtSigned(decimal amount) => (amount > 0m ? "+" : string.Empty) + amount.ToString("0.00", culture) + " €";

        var sb = new StringBuilder();

        if (!result.TenantBelongsToProperty)
        {
            sb.AppendLine(isSpanish
                ? "No se puede explicar la cuota: el inquilino no pertenece a la vivienda activa."
                : "Cannot explain charge: the tenant does not belong to the active property.");
            return sb.ToString().TrimEnd();
        }

        sb.AppendLine(isSpanish
            ? $"Explicación de cuota — {result.TenantName} ({result.Year:0000}-{result.Month:00})"
            : $"Charge Explanation — {result.TenantName} ({result.Year:0000}-{result.Month:00})");
        sb.AppendLine(new string('─', 48));

        if (result.HasPersistedPayment && result.PersistedPayment != null)
        {
            var p = result.PersistedPayment;
            sb.AppendLine(isSpanish ? "[Pago histórico guardado en base de datos]" : "[Persisted historical payment]");
            sb.AppendLine(isSpanish
                ? $"• Renta esperada guardada: {Fmt(p.ExpectedRentAmount)}"
                : $"• Saved expected rent: {Fmt(p.ExpectedRentAmount)}");
            sb.AppendLine(isSpanish
                ? $"• Gastos esperados guardados: {Fmt(p.ExpectedExpenseAmount)}"
                : $"• Saved expected expenses: {Fmt(p.ExpectedExpenseAmount)}");
            sb.AppendLine(isSpanish
                ? $"• Total esperado guardado: {Fmt(p.ExpectedTotal)}"
                : $"• Saved expected total: {Fmt(p.ExpectedTotal)}");
            sb.AppendLine(isSpanish
                ? $"• Importe realmente cobrado: {Fmt(p.PaidAmount)} (Estado: {(p.Status == PaymentStatus.Paid ? "Pagado" : "Parcial")})"
                : $"• Actual paid amount: {Fmt(p.PaidAmount)} (Status: {p.Status})");
            sb.AppendLine(isSpanish
                ? $"• Fecha de pago: {(p.PaidDate.HasValue ? p.PaidDate.Value.ToString("yyyy-MM-dd", culture) : "Sin fecha")}"
                : $"• Paid date: {(p.PaidDate.HasValue ? p.PaidDate.Value.ToString("yyyy-MM-dd", culture) : "None")}");
            sb.AppendLine(isSpanish
                ? $"• Saldo previo (periodos de devengo anteriores a {result.Year:0000}-{result.Month:00}): {FmtSigned(result.PriorBalanceBeforePeriod)}"
                : $"• Prior balance (accrual periods strictly before {result.Year:0000}-{result.Month:00}): {FmtSigned(result.PriorBalanceBeforePeriod)}");
            sb.AppendLine();
        }

        if (result.IsRecalculationIncluded && result.Recalculated != null)
        {
            var rec = result.Recalculated;
            var charge = rec.Charge;

            sb.AppendLine(result.HasPersistedPayment
                ? (isSpanish
                    ? "[Recálculo orientativo con reglas y datos actuales — NO es el cobro histórico]"
                    : "[Reference recalculation using current rules/data — NOT the historical record]")
                : (isSpanish
                    ? "[Cálculo determinista de cuota pendiente]"
                    : "[Deterministic pending charge calculation]"));

            sb.AppendLine(isSpanish
                ? $"• Renta base: {Fmt(charge.ExpectedRentAmount)}"
                : $"• Base rent: {Fmt(charge.ExpectedRentAmount)}");

            if (charge.ExpensePaymentType == ExpensePaymentType.Fixed)
            {
                sb.AppendLine(isSpanish
                    ? $"• Gastos fijos pactados: {Fmt(charge.ExpectedExpenseAmount)}"
                    : $"• Agreed fixed expenses: {Fmt(charge.ExpectedExpenseAmount)}");
            }
            else
            {
                sb.AppendLine(isSpanish
                    ? $"• Tipo de gastos: Variable (facturas registradas en el mes operativo {rec.InvoiceYear:0000}-{rec.InvoiceMonth:00}; cobertura contractual previa M-1: {charge.PreviousMonthCoveredDays}/{charge.PreviousMonthTotalDays} días)"
                    : $"• Expense type: Variable (invoices registered in operational month {rec.InvoiceYear:0000}-{rec.InvoiceMonth:00}; prior M-1 contractual coverage: {charge.PreviousMonthCoveredDays}/{charge.PreviousMonthTotalDays} days)");

                if (rec.ExpenseLines.Count > 0)
                {
                    sb.AppendLine(isSpanish
                        ? "  Desglose por factura (redondeo simétrico por línea alejándose de cero):"
                        : "  Per-invoice breakdown (symmetric per-line rounding away from zero):");
                    foreach (var line in rec.ExpenseLines)
                    {
                        string pctSource = line.IsOverride
                            ? (isSpanish ? "excepción" : "override")
                            : (isSpanish ? "base" : "base");
                        sb.AppendLine($"  - {line.CategoryName}: {Fmt(line.InvoiceAmount)} × {line.AppliedPercentage.ToString("0.##", culture)}% ({pctSource}) = {line.RawShare.ToString("0.######", culture)} → {Fmt(line.RoundedShare)}");
                    }
                }

                if (rec.ExcludedInvoices.Count > 0)
                {
                    sb.AppendLine(isSpanish ? "  Facturas excluidas:" : "  Excluded invoices:");
                    foreach (var ex in rec.ExcludedInvoices)
                    {
                        sb.AppendLine($"  - {ex.CategoryName}: {Fmt(ex.InvoiceAmount)} ({(isSpanish ? ex.Reason : "Non-chargeable category")})");
                    }
                }

                if (charge.RequiresExpenseReview)
                {
                    sb.AppendLine(isSpanish
                        ? $"• Gastos propuestos: {Fmt(charge.ExpectedExpenseAmount)} (no definitivo; referencia mes completo: {Fmt(charge.ReferenceFullMonthExpenseAmount ?? 0m)})"
                        : $"• Proposed expenses: {Fmt(charge.ExpectedExpenseAmount)} (non-definitive; full-month reference: {Fmt(charge.ReferenceFullMonthExpenseAmount ?? 0m)})");
                }
                else
                {
                    sb.AppendLine(isSpanish
                        ? $"• Total gastos variables (suma de líneas redondeadas): {Fmt(charge.ExpectedExpenseAmount)}"
                        : $"• Total variable expenses (sum of rounded lines): {Fmt(charge.ExpectedExpenseAmount)}");
                }
            }

            sb.AppendLine(isSpanish
                ? $"• Subtotal cuota: {Fmt(rec.Breakdown.Subtotal)}"
                : $"• Charge subtotal: {Fmt(rec.Breakdown.Subtotal)}");
            sb.AppendLine(isSpanish
                ? $"• Saldo previo (< {result.Year:0000}-{result.Month:00} por devengo): {FmtSigned(rec.Breakdown.PriorBalance)}"
                : $"• Prior balance (< {result.Year:0000}-{result.Month:00} by accrual): {FmtSigned(rec.Breakdown.PriorBalance)}");

            if (rec.Breakdown.CreditAppliedAmount > 0m || rec.Breakdown.RemainingCreditAmount > 0m)
            {
                sb.AppendLine(isSpanish
                    ? $"• Crédito aplicado: {Fmt(rec.Breakdown.CreditAppliedAmount)} | Crédito restante para meses posteriores: {Fmt(rec.Breakdown.RemainingCreditAmount)}"
                    : $"• Credit applied: {Fmt(rec.Breakdown.CreditAppliedAmount)} | Remaining credit for later months: {Fmt(rec.Breakdown.RemainingCreditAmount)}");
            }

            sb.AppendLine(isSpanish
                ? $"• Cuantía sugerida a cobrar: {Fmt(rec.Breakdown.SuggestedPaidAmount)}"
                : $"• Suggested payable amount: {Fmt(rec.Breakdown.SuggestedPaidAmount)}");
            sb.AppendLine();
        }

        var notices = isSpanish ? result.Notices : result.NoticesEn;
        if (notices.Count > 0)
        {
            sb.AppendLine(isSpanish ? "[Avisos y límites]" : "[Notices & boundaries]");
            foreach (var notice in notices)
            {
                sb.AppendLine($"• {notice}");
            }
        }

        return sb.ToString().TrimEnd();
    }
}
