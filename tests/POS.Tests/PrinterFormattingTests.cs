using POS.Hardware.Printing;
using POS.Shared;
using Xunit;

namespace POS.Tests;

public sealed class PrinterFormattingTests
{
    private static OrderDetail SampleOrder(int reprintCount = 0) => new(
        Id: 1,
        InvoiceNumber: "SI-00000001",
        ManualInvoiceNumber: "",
        BirInvoiceSequence: 1,
        QueueNumber: 7,
        PatientName: "Juan Dela Cruz",
        DoctorName: "Dr. Santos",
        DoctorLicense: "PRC-12345",
        DiscountType: DiscountType.SeniorCitizen,
        DiscountIdNumber: "OSCA-9988",
        DiscountHolderName: "Juan Dela Cruz",
        SubtotalAmount: 112.00m,
        DiscountAmount: 20.00m,
        VatableSales: 0m,
        VatExemptSales: 80.00m,
        ZeroRatedSales: 0m,
        VatAmount: 0m,
        TotalAmount: 80.00m,
        PaymentStatus: PaymentStatus.Paid,
        OrderStatus: OrderStatus.Pending,
        CashierUserId: 1,
        CashierUsername: "admin",
        BuyerName: "Juan Dela Cruz",
        BuyerAddress: "Manila",
        BuyerTin: "",
        ReprintCount: reprintCount,
        VoidReason: "",
        VoidedAt: null,
        PaymentMethod: PaymentMethod.Cash,
        AmountTendered: 100.00m,
        ChangeGiven: 20.00m,
        CreatedAt: "2026-12-25T12:00:00Z",
        Items:
        [
            new OrderLineDetail(1, 1, "Paracetamol (Biogesic)", "500mg", "Tablet", false, 1, "LOT-1", "2028-01-01", 10, 11.20m, 112.00m)
        ]);

    [Fact]
    public void BuildBirSalesInvoice_ThrowsWhenBirModeDisabled()
    {
        var settings = new AppConfigSettings(BirPosModeEnabled: false);
        Assert.Throws<InvalidOperationException>(() =>
            ReceiptFormatter.BuildBirSalesInvoice(SampleOrder(), settings));
    }

    [Fact]
    public void BuildBirSalesInvoice_IncludesMandatoryFieldsAndReprintWatermark()
    {
        var settings = new AppConfigSettings(
            StoreName: "Sample Drugstore",
            StoreAddress: "Makati City",
            StoreTin: "123-456-789",
            BirPosModeEnabled: true,
            BirMinNumber: "MIN-001122",
            BirPtuNumber: "PTU-998877",
            BirAccreditationNumber: "ACC-445566",
            BirDeveloperName: "PharmacyPOS");

        var originalText = EscPosBuilder.ExtractPrintableText(
            ReceiptFormatter.BuildBirSalesInvoice(SampleOrder(reprintCount: 0), settings, isReprint: false));
        Assert.Contains("SALES INVOICE", originalText);
        Assert.Contains("MIN: MIN-001122", originalText);
        Assert.Contains("PTU No: PTU-998877", originalText);
        Assert.Contains("Accred No: ACC-445566", originalText);
        Assert.DoesNotContain("*** REPRINT ***", originalText);

        var reprintText = EscPosBuilder.ExtractPrintableText(
            ReceiptFormatter.BuildBirSalesInvoice(SampleOrder(reprintCount: 1), settings, isReprint: true));
        Assert.Contains("*** REPRINT ***", reprintText);
    }

    [Fact]
    public async Task BuildInternalQueueTicket_HasNoPrices_AndFileDebugTransportWritesFiles()
    {
        var spoolDir = Path.Combine(Path.GetTempPath(), $"pos-spool-{Guid.NewGuid():N}");
        try
        {
            var settings = new AppConfigSettings(
                BirPosModeEnabled: false,
                PrinterTransport: PrinterTransportType.FileDebug,
                PrinterTarget: spoolDir);
            var bytes = ReceiptFormatter.BuildInternalQueueTicket(SampleOrder(), settings);
            var text = EscPosBuilder.ExtractPrintableText(bytes);

            Assert.Contains("QUEUE NUMBER", text);
            Assert.Contains("#7", text);
            Assert.Contains("NOT A SALES INVOICE", text);
            Assert.DoesNotContain("80.00", text);
            Assert.DoesNotContain("112.00", text);

            var printerSvc = new PrinterService(spoolDir);
            await printerSvc.PrintQueueTicketAsync(SampleOrder(), settings);
            Assert.NotEmpty(Directory.GetFiles(spoolDir, "*.bin"));
            Assert.NotEmpty(Directory.GetFiles(spoolDir, "*.txt"));
        }
        finally
        {
            if (Directory.Exists(spoolDir)) Directory.Delete(spoolDir, true);
        }
    }
}
