using System.Globalization;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public static class FefoAllocator
{
    public static async Task<IReadOnlyList<BatchAllocation>> AllocateAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long medicineId,
        int requestedQuantity,
        DateOnly today,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(requestedQuantity);

        var allocations = new List<BatchAllocation>();
        var remainingToAllocate = requestedQuantity;
        var available = 0;
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT Id, QuantityRemaining
            FROM MedicineBatches
            WHERE MedicineId = $medicineId
              AND Status = 'Active'
              AND QuantityRemaining > 0
              AND ExpiryDate > $today
            ORDER BY ExpiryDate ASC, ReceivedAt ASC, Id ASC;
            """;
        command.Parameters.AddWithValue("$medicineId", medicineId);
        command.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var batchId = reader.GetInt64(0);
            var quantityRemaining = reader.GetInt32(1);
            available = checked(available + quantityRemaining);
            if (remainingToAllocate == 0)
            {
                continue;
            }

            var quantity = Math.Min(remainingToAllocate, quantityRemaining);
            allocations.Add(new BatchAllocation(batchId, quantity));
            remainingToAllocate -= quantity;
        }

        if (remainingToAllocate > 0)
        {
            throw new InsufficientStockException(medicineId, requestedQuantity, available);
        }

        return allocations;
    }
}
