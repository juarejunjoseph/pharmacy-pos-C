namespace POS.Shared;

public enum BatchStatus
{
    Active,
    Quarantined,
    Expired,
    Depleted
}

public enum StockMovementType
{
    ReceiveGrn,
    SaleDispense,
    SaleVoid,
    AdjustmentAdd,
    AdjustmentSub,
    ReturnSupplier,
    Quarantine
}

public enum StockAdjustmentReason
{
    Damaged,
    Expired,
    CountCorrection,
    SupplierReturn
}

public sealed record BatchAllocation(long BatchId, int Quantity);

public sealed record ExpiringBatch(
    long BatchId,
    long MedicineId,
    string MedicineName,
    string BatchNumber,
    DateOnly ExpiryDate,
    int QuantityRemaining,
    int DaysUntilExpiry);

public sealed class InsufficientStockException(long medicineId, int requested, int available)
    : InvalidOperationException(
        $"Medicine {medicineId} has {available} valid base units available; {requested} were requested.")
{
    public long MedicineId { get; } = medicineId;
    public int Requested { get; } = requested;
    public int Available { get; } = available;
}

public static class PackUnitConverter
{
    public static int ToBaseUnits(int packCount, int unitsPerPack)
    {
        if (packCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(packCount), "Pack count must be positive.");
        }

        if (unitsPerPack <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(unitsPerPack), "Units per pack must be positive.");
        }

        return checked(packCount * unitsPerPack);
    }
}
