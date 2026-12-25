using System.Globalization;
using POS.Shared;

namespace POS.Hardware.Printing;

public static class ReceiptFormatter
{
    public static byte[] BuildBirSalesInvoice(
        OrderDetail order,
        AppConfigSettings settings,
        bool isReprint = false)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(settings);

        // HARD BIR COMPLIANCE GUARD: Never print an official/thermal sales invoice
        // until the pharmacy has obtained a BIR PTU and enabled BIR POS Mode.
        if (!settings.BirPosModeEnabled)
        {
            throw new InvalidOperationException(
                "BIR POS Mode is disabled. Thermal sales invoice printing is locked until BIR Accreditation and PTU are obtained.");
        }

        var w = Math.Clamp(settings.PrinterPaperWidthChars, 32, 80);
        var b = new EscPosBuilder().Initialize();

        b.AlignCenter()
         .Bold(true).Line(settings.StoreName).Bold(false);

        if (!string.IsNullOrWhiteSpace(settings.StoreAddress))
        {
            b.Line(settings.StoreAddress);
        }
        if (!string.IsNullOrWhiteSpace(settings.StoreTin))
        {
            var vatLabel = settings.VatRegistered ? "VAT REG" : "NON-VAT REG";
            b.Line($"{vatLabel} TIN: {settings.StoreTin}-{settings.StoreBranchCode}");
        }
        if (!string.IsNullOrWhiteSpace(settings.StorePhone))
        {
            b.Line($"Tel: {settings.StorePhone}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirMinNumber))
        {
            b.Line($"MIN: {settings.BirMinNumber}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirMachineSerial))
        {
            b.Line($"SN: {settings.BirMachineSerial}");
        }

        b.Divider('-', w)
         .Bold(true).DoubleSize(false).Line("SALES INVOICE").Bold(false);

        if (isReprint || order.ReprintCount > 0)
        {
            b.Bold(true).Line("*** REPRINT ***").Bold(false);
        }
        if (order.OrderStatus == OrderStatus.Voided)
        {
            b.Bold(true).Line("*** VOIDED ***").Bold(false);
        }

        b.AlignLeft()
         .Divider('-', w)
         .TwoColumn("SI No:", order.InvoiceNumber, w)
         .TwoColumn("Date/Time:", order.CreatedAt, w)
         .TwoColumn("Cashier:", order.CashierUsername, w)
         .TwoColumn("Queue No:", $"#{order.QueueNumber}", w)
         .Divider('-', w);

        foreach (var item in order.Items)
        {
            var name = $"{item.MedicineName} {item.Strength}";
            b.Line(name);
            var qtyPrice = $"  {item.QuantityInBaseUnits} {item.BaseUnit} x {item.UnitPrice:N2}";
            var sub = $"{item.Subtotal:N2}";
            if (item.IsVatExempt)
            {
                sub += " E";
            }
            b.TwoColumn(qtyPrice, sub, w);
        }

        b.Divider('-', w)
         .TwoColumn("Gross Subtotal:", $"PHP {order.SubtotalAmount:N2}", w);

        if (order.DiscountAmount > 0m || order.DiscountType != DiscountType.None)
        {
            b.TwoColumn($"Discount ({order.DiscountType}):", $"-PHP {order.DiscountAmount:N2}", w);
            if (!string.IsNullOrWhiteSpace(order.DiscountIdNumber))
            {
                b.TwoColumn("ID Number:", order.DiscountIdNumber, w);
            }
            if (!string.IsNullOrWhiteSpace(order.DiscountHolderName))
            {
                b.TwoColumn("ID Holder:", order.DiscountHolderName, w);
            }
        }

        b.Bold(true)
         .TwoColumn("TOTAL AMOUNT DUE:", $"PHP {order.TotalAmount:N2}", w)
         .Bold(false)
         .TwoColumn($"Payment ({order.PaymentMethod}):", $"PHP {order.AmountTendered:N2}", w)
         .TwoColumn("Change:", $"PHP {order.ChangeGiven:N2}", w)
         .Divider('-', w)
         .TwoColumn("VATable Sales:", $"PHP {order.VatableSales:N2}", w)
         .TwoColumn("VAT-Exempt Sales:", $"PHP {order.VatExemptSales:N2}", w)
         .TwoColumn("Zero-Rated Sales:", $"PHP {order.ZeroRatedSales:N2}", w)
         .TwoColumn($"VAT ({settings.VatRate * 100m:0}%):", $"PHP {order.VatAmount:N2}", w)
         .Divider('-', w);

        b.Line($"Buyer: {(string.IsNullOrWhiteSpace(order.BuyerName) ? "____________________________" : order.BuyerName)}");
        b.Line($"Address: {(string.IsNullOrWhiteSpace(order.BuyerAddress) ? "__________________________" : order.BuyerAddress)}");
        b.Line($"TIN: {(string.IsNullOrWhiteSpace(order.BuyerTin) ? "______________________________" : order.BuyerTin)}");

        if (order.DiscountType is DiscountType.SeniorCitizen or DiscountType.PWD or DiscountType.SoloParent or DiscountType.NAAC)
        {
            b.Line(string.Empty)
             .Line("Signature: ________________________");
        }

        b.Divider('-', w)
         .AlignCenter();

        if (!string.IsNullOrWhiteSpace(settings.BirDeveloperName))
        {
            b.Line($"POS Provider: {settings.BirDeveloperName}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirDeveloperAddress))
        {
            b.Line(settings.BirDeveloperAddress);
        }
        if (!string.IsNullOrWhiteSpace(settings.BirDeveloperTin))
        {
            b.Line($"Provider TIN: {settings.BirDeveloperTin}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirAccreditationNumber))
        {
            b.Line($"Accred No: {settings.BirAccreditationNumber}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirAccreditationDateIssued))
        {
            b.Line($"Date Issued: {settings.BirAccreditationDateIssued}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirPtuNumber))
        {
            b.Line($"PTU No: {settings.BirPtuNumber}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirPtuDateIssued))
        {
            b.Line($"PTU Date Issued: {settings.BirPtuDateIssued}");
        }

        b.Line(string.Empty)
         .Line("THIS DOCUMENT SERVES AS YOUR SALES INVOICE")
         .Feed(4)
         .Cut();

        if (settings.OpenCashDrawerOnPrint && !isReprint)
        {
            b.OpenCashDrawer();
        }

        return b.Build();
    }

    public static byte[] BuildInternalQueueTicket(OrderDetail order, AppConfigSettings settings)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(settings);

        var w = Math.Clamp(settings.PrinterPaperWidthChars, 32, 80);
        // Strictly NO prices, totals, or invoice wording on internal queue tickets
        return new EscPosBuilder()
            .Initialize()
            .AlignCenter()
            .Bold(true).Line(settings.StoreName).Bold(false)
            .Divider('-', w)
            .Line("QUEUE NUMBER")
            .Bold(true).DoubleSize(true).Line($"#{order.QueueNumber}").DoubleSize(false).Bold(false)
            .Line(string.Empty)
            .Line(order.CreatedAt)
            .Divider('-', w)
            .Line("INTERNAL QUEUE TICKET")
            .Line("NOT A SALES INVOICE")
            .Line("NOT VALID FOR INPUT TAX CLAIM")
            .Feed(4)
            .Cut()
            .Build();
    }

    public static byte[] BuildReadingReceipt(ShiftReadingRecord reading, AppConfigSettings settings)
    {
        ArgumentNullException.ThrowIfNull(reading);
        ArgumentNullException.ThrowIfNull(settings);

        var w = Math.Clamp(settings.PrinterPaperWidthChars, 32, 80);
        var b = new EscPosBuilder().Initialize().AlignLeft();
        foreach (var line in reading.RawTextSnapshot.Split('\n'))
        {
            b.Line(line.TrimEnd('\r'));
        }
        return b.Divider('-', w).Feed(4).Cut().Build();
    }

    public static byte[] BuildTestSlip(AppConfigSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var w = Math.Clamp(settings.PrinterPaperWidthChars, 32, 80);
        return new EscPosBuilder()
            .Initialize()
            .AlignCenter()
            .Bold(true).Line(settings.StoreName).Bold(false)
            .Divider('=', w)
            .Line("PRINTER CONNECTION TEST")
            .Line("NOT A RECEIPT / NOT A SALES INVOICE")
            .Divider('-', w)
            .AlignLeft()
            .TwoColumn("Transport:", settings.PrinterTransport.ToString(), w)
            .TwoColumn("Paper Width:", $"{w} chars", w)
            .TwoColumn("BIR Mode:", settings.BirPosModeEnabled ? "ENABLED" : "HIDDEN (Core Mode)", w)
            .TwoColumn("Timestamp:", DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), w)
            .Divider('=', w)
            .Feed(4)
            .Cut()
            .Build();
    }
}
