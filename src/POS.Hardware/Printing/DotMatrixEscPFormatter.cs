using System.Globalization;
using System.Text;
using POS.Shared;

namespace POS.Hardware.Printing;

/// <summary>
/// Cross-platform ESC/P coordinate formatter for dot-matrix printers (e.g., Epson LX-310)
/// printing onto pre-printed BIR Loose-Leaf continuous sales invoice forms.
/// Only usable legally when the pharmacy holds an approved BIR Loose-Leaf PTU.
/// </summary>
public static class DotMatrixEscPFormatter
{
    public static byte[] BuildLooseLeafInvoice(
        OrderDetail order,
        AppConfigSettings settings,
        int leftMarginCols = 2)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.BirPosModeEnabled)
        {
            throw new InvalidOperationException(
                "BIR POS/Loose-Leaf Mode is disabled. Do not print onto manual pre-printed booklets without a BIR Loose-Leaf PTU.");
        }

        var margin = new string(' ', Math.Max(0, leftMarginCols));
        var sb = new StringBuilder();
        sb.Append("\x1B\x40"); // ESC @ initialize
        sb.Append("\x1B\x50"); // 10 CPI Pica

        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}DATE: {order.CreatedAt[..Math.Min(10, order.CreatedAt.Length)]}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}SOLD TO: {(string.IsNullOrWhiteSpace(order.BuyerName) ? order.PatientName : order.BuyerName)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}TIN: {order.BuyerTin}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}ADDRESS: {order.BuyerAddress}");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"QTY",-8} {"UNIT",-8} {"DESCRIPTION",-36} {"UNIT PRICE",12} {"AMOUNT",12}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{new string('-', 80)}");

        foreach (var item in order.Items)
        {
            var desc = $"{item.MedicineName} {item.Strength}";
            if (desc.Length > 36) desc = desc[..36];
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"{margin}{item.QuantityInBaseUnits,-8} {item.BaseUnit,-8} {desc,-36} {item.UnitPrice,12:N2} {item.Subtotal,12:N2}");
        }

        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{new string('-', 80)}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"VATable Sales:",64} {order.VatableSales,12:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"VAT-Exempt Sales:",64} {order.VatExemptSales,12:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"Less Discount:",64} {order.DiscountAmount,12:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"VAT Amount:",64} {order.VatAmount,12:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{margin}{"TOTAL AMOUNT DUE:",64} {order.TotalAmount,12:N2}");
        sb.Append('\x0C'); // Form feed

        return Encoding.ASCII.GetBytes(sb.ToString());
    }
}
