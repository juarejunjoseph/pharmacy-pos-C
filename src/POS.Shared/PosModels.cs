namespace POS.Shared;

public enum UserRole
{
    Admin,
    Pharmacist,
    Cashier
}

public enum DiscountType
{
    None,
    SeniorCitizen,
    PWD,
    SoloParent,
    NAAC,
    Promo
}

public enum OrderStatus
{
    Pending,
    ReadyForPickup,
    Completed,
    Voided
}

public enum PaymentMethod
{
    Cash,
    Card,
    EWallet
}

public enum PaymentStatus
{
    Unpaid,
    Paid
}

public enum PrinterTransportType
{
    Disabled,
    WindowsSpooler,
    NetworkTcp,
    SerialPort,
    DotMatrixEscP,
    FileDebug
}

public enum ReadingType
{
    XReading,
    ZReading
}

public sealed record UserAccount(
    long Id,
    string Username,
    UserRole Role,
    bool IsActive,
    string CreatedAt);

public sealed record MedicineRecord(
    long Id,
    string? Barcode,
    string GenericName,
    string BrandName,
    string Strength,
    string DosageForm,
    string BaseUnit,
    string PackUnit,
    int UnitsPerPack,
    decimal SellingPricePerBaseUnit,
    bool IsPrescriptionRequired,
    bool IsVatExempt,
    int ReorderLevelInBaseUnits,
    bool IsActive,
    long AvailableStock = 0,
    string? EarliestExpiry = null);

public sealed record MedicineUpsertRequest(
    string? Barcode,
    string GenericName,
    string BrandName,
    string Strength,
    string DosageForm,
    string BaseUnit,
    string PackUnit,
    int UnitsPerPack,
    decimal SellingPricePerBaseUnit,
    bool IsPrescriptionRequired,
    bool IsVatExempt,
    int ReorderLevelInBaseUnits,
    bool IsActive = true);

public sealed record MedicineBatchRecord(
    long Id,
    long MedicineId,
    string BatchNumber,
    DateOnly ExpiryDate,
    decimal CostPricePerBaseUnit,
    int QuantityReceived,
    int QuantityRemaining,
    string ShelfLocation,
    BatchStatus Status,
    string ReceivedAt);

public sealed record StockMovementRecord(
    long Id,
    long MedicineId,
    string MedicineName,
    long BatchId,
    string BatchNumber,
    string MovementType,
    int QuantityDelta,
    int BalanceAfter,
    string ReferenceNumber,
    string ReasonNote,
    long UserId,
    string Username,
    string CreatedAt);

public sealed record AuditLogRecord(
    long Id,
    long UserId,
    string Username,
    string Action,
    string Details,
    string CreatedAt);

public sealed record TaxLineInput(
    long MedicineId,
    decimal UnitPricePerBaseUnit,
    int QuantityInBaseUnits,
    bool IsVatExempt);

public sealed record TaxComputationResult(
    decimal GrossSubtotal,
    decimal DiscountAmount,
    decimal NetTotal,
    decimal VatableSales,
    decimal VatExemptSales,
    decimal ZeroRatedSales,
    decimal VatAmount);

public sealed record CheckoutItemRequest(
    long MedicineId,
    int Quantity,
    bool IsPackUnit = false);

public sealed record CheckoutRequest(
    IReadOnlyList<CheckoutItemRequest> Items,
    DiscountType DiscountType = DiscountType.None,
    decimal PromoDiscountAmount = 0m,
    string DiscountIdNumber = "",
    string DiscountHolderName = "",
    string PatientName = "",
    string DoctorName = "",
    string DoctorLicense = "",
    string ManualInvoiceNumber = "",
    string BuyerName = "",
    string BuyerAddress = "",
    string BuyerTin = "",
    PaymentMethod PaymentMethod = PaymentMethod.Cash,
    decimal AmountTendered = 0m,
    bool PayImmediately = false);

public sealed record TenderOrderRequest(
    PaymentMethod PaymentMethod,
    decimal AmountTendered,
    string ManualInvoiceNumber = "",
    bool CompleteImmediately = false);

public sealed record OrderSummary(
    long Id,
    string InvoiceNumber,
    string ManualInvoiceNumber,
    long? BirInvoiceSequence,
    int QueueNumber,
    string PatientName,
    DiscountType DiscountType,
    decimal SubtotalAmount,
    decimal DiscountAmount,
    decimal TotalAmount,
    PaymentStatus PaymentStatus,
    OrderStatus OrderStatus,
    long CashierUserId,
    string CashierUsername,
    int ReprintCount,
    string CreatedAt);

public sealed record OrderLineDetail(
    long Id,
    long MedicineId,
    string MedicineName,
    string Strength,
    string BaseUnit,
    bool IsVatExempt,
    long BatchId,
    string BatchNumber,
    string ExpiryDate,
    int QuantityInBaseUnits,
    decimal UnitPrice,
    decimal Subtotal);

public sealed record OrderDetail(
    long Id,
    string InvoiceNumber,
    string ManualInvoiceNumber,
    long? BirInvoiceSequence,
    int QueueNumber,
    string PatientName,
    string DoctorName,
    string DoctorLicense,
    DiscountType DiscountType,
    string DiscountIdNumber,
    string DiscountHolderName,
    decimal SubtotalAmount,
    decimal DiscountAmount,
    decimal VatableSales,
    decimal VatExemptSales,
    decimal ZeroRatedSales,
    decimal VatAmount,
    decimal TotalAmount,
    PaymentStatus PaymentStatus,
    OrderStatus OrderStatus,
    long CashierUserId,
    string CashierUsername,
    string BuyerName,
    string BuyerAddress,
    string BuyerTin,
    int ReprintCount,
    string VoidReason,
    string? VoidedAt,
    PaymentMethod PaymentMethod,
    decimal AmountTendered,
    decimal ChangeGiven,
    string CreatedAt,
    IReadOnlyList<OrderLineDetail> Items);

public sealed record AppConfigSettings(
    string StoreName = "PharmacyPOS Clinic & Drugstore",
    string StoreAddress = "",
    string StoreTin = "",
    string StoreBranchCode = "00000",
    string StorePhone = "",
    bool VatRegistered = true,
    decimal VatRate = 0.12m,
    bool BirPosModeEnabled = false,
    string BirMinNumber = "",
    string BirPtuNumber = "",
    string BirPtuDateIssued = "",
    string BirMachineSerial = "",
    string BirAccreditationNumber = "",
    string BirAccreditationDateIssued = "",
    string BirDeveloperName = "",
    string BirDeveloperAddress = "",
    string BirDeveloperTin = "",
    long BirLastInvoiceSequence = 0,
    decimal BirAccumulatingGrandTotal = 0m,
    int BirResetCounter = 0,
    PrinterTransportType PrinterTransport = PrinterTransportType.Disabled,
    string PrinterTarget = "",
    int PrinterTcpPort = 9100,
    int PrinterSerialBaud = 9600,
    int PrinterPaperWidthChars = 48,
    bool OpenCashDrawerOnPrint = false,
    int ServerPort = 5050,
    IReadOnlyDictionary<string, string>? ShortcutKeys = null);

public static class PosShortcutDefaults
{
    public static readonly string[] ValidKeys =
        ["F1", "F2", "F3", "F4", "F5", "F6", "F7", "F8", "F9", "F10", "F11", "F12"];

    public static readonly string[] ValidActions =
    [
        "FocusBarcode",
        "FocusSearch",
        "ChangeQty",
        "ToggleUnit",
        "CycleDiscount",
        "HoldCart",
        "RecallCart",
        "RemoveCartItem",
        "FocusPatientRx",
        "ClearCart",
        "TenderCash",
        "TenderNonCash",
        "SubmitOrComplete",
        "CallQueue",
        "VoidOrder",
        "MarkCompleted",
        "Disabled"
    ];

    private static readonly HashSet<string> ValidActionSet = new(ValidActions, StringComparer.Ordinal);

    public static Dictionary<string, string> CreateDefault() => new(StringComparer.Ordinal)
    {
        ["F1"] = "FocusBarcode",
        ["F2"] = "FocusSearch",
        ["F3"] = "ChangeQty",
        ["F4"] = "ToggleUnit",
        ["F5"] = "CycleDiscount",
        ["F6"] = "HoldCart",
        ["F7"] = "RecallCart",
        ["F8"] = "RemoveCartItem",
        ["F9"] = "FocusPatientRx",
        ["F10"] = "ClearCart",
        ["F11"] = "TenderCash",
        ["F12"] = "SubmitOrComplete"
    };

    public static Dictionary<string, string> Normalize(IReadOnlyDictionary<string, string>? input)
    {
        var result = CreateDefault();
        if (input is null)
        {
            return result;
        }

        foreach (var key in ValidKeys)
        {
            if (input.TryGetValue(key, out var action) &&
                !string.IsNullOrWhiteSpace(action) &&
                ValidActionSet.Contains(action.Trim()))
            {
                result[key] = action.Trim();
            }
        }

        return result;
    }
}

public sealed record ShiftReadingRecord(
    long Id,
    ReadingType ReadingType,
    string BusinessDate,
    int TransactionCount,
    int VoidCount,
    decimal GrossSales,
    decimal DiscountTotal,
    decimal NetSales,
    decimal VatableSales,
    decimal VatExemptSales,
    decimal ZeroRatedSales,
    decimal VatAmount,
    decimal CashTotal,
    decimal CardTotal,
    decimal EWalletTotal,
    string BeginningInvoice,
    string EndingInvoice,
    decimal PreviousGrandTotal,
    decimal NewGrandTotal,
    int ResetCounter,
    string RawTextSnapshot,
    long UserId,
    string Username,
    string CreatedAt);

public sealed record EJournalEntryRecord(
    long Id,
    string BusinessDate,
    string EntryType,
    string ReferenceNumber,
    string ContentText,
    long UserId,
    string CreatedAt);

public sealed record DailySalesSummary(
    string BusinessDate,
    int CompletedCount,
    int VoidCount,
    decimal GrossSales,
    decimal DiscountTotal,
    decimal NetSales,
    decimal VatableSales,
    decimal VatExemptSales,
    decimal ZeroRatedSales,
    decimal VatAmount,
    decimal CashTotal,
    decimal CardTotal,
    decimal EWalletTotal,
    long BirLastInvoiceSequence,
    decimal BirAccumulatingGrandTotal);

public sealed record QueueBoardItem(
    long OrderId,
    int QueueNumber,
    OrderStatus OrderStatus,
    string UpdatedAt);
