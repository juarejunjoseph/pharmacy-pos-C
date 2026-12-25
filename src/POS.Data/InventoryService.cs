using System.Globalization;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class InventoryService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<long> ReceiveGoodsAsync(
        long medicineId,
        string batchNumber,
        DateOnly expiryDate,
        int packCount,
        int unitsPerPack,
        decimal costPricePerBaseUnit,
        string shelfLocation,
        string grnNumber,
        long userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(shelfLocation);
        ArgumentException.ThrowIfNullOrWhiteSpace(grnNumber);
        ArgumentOutOfRangeException.ThrowIfNegative(costPricePerBaseUnit);
        if (expiryDate <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            throw new ArgumentOutOfRangeException(nameof(expiryDate), "Goods must not be expired on receipt.");
        }

        var quantity = PackUnitConverter.ToBaseUnits(packCount, unitsPerPack);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToString("O");
        long batchId;
        int balanceAfter;

        await using (var findBatch = connection.CreateCommand())
        {
            findBatch.Transaction = transaction;
            findBatch.CommandText = """
                SELECT Id, ExpiryDate, Status, QuantityRemaining
                FROM MedicineBatches
                WHERE MedicineId = $medicineId AND BatchNumber = $batchNumber;
                """;
            findBatch.Parameters.AddWithValue("$medicineId", medicineId);
            findBatch.Parameters.AddWithValue("$batchNumber", batchNumber.Trim());
            await using var reader = await findBatch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                batchId = reader.GetInt64(0);
                var existingExpiry = reader.GetString(1);
                var status = reader.GetString(2);
                balanceAfter = reader.GetInt32(3);
                if (existingExpiry != expiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    || status is nameof(BatchStatus.Quarantined) or nameof(BatchStatus.Expired))
                {
                    throw new InvalidOperationException(
                        "The batch exists with a different expiry or is expired/quarantined.");
                }
                await reader.DisposeAsync().ConfigureAwait(false);

                balanceAfter = checked(balanceAfter + quantity);
                await using var update = connection.CreateCommand();
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE MedicineBatches
                    SET QuantityReceived = QuantityReceived + $quantity,
                        QuantityRemaining = $balance,
                        CostPricePerBaseUnit = $cost,
                        ShelfLocation = $shelf,
                        Status = 'Active'
                    WHERE Id = $batchId;
                    """;
                update.Parameters.AddWithValue("$quantity", quantity);
                update.Parameters.AddWithValue("$balance", balanceAfter);
                update.Parameters.AddWithValue("$cost", costPricePerBaseUnit);
                update.Parameters.AddWithValue("$shelf", shelfLocation.Trim());
                update.Parameters.AddWithValue("$batchId", batchId);
                await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await reader.DisposeAsync().ConfigureAwait(false);
                await using var insert = connection.CreateCommand();
                insert.Transaction = transaction;
                insert.CommandText = """
                    INSERT INTO MedicineBatches
                        (MedicineId, BatchNumber, ExpiryDate, CostPricePerBaseUnit,
                         QuantityReceived, QuantityRemaining, ShelfLocation, Status, ReceivedAt)
                    VALUES
                        ($medicineId, $batchNumber, $expiry, $cost, $quantity, $quantity,
                         $shelf, 'Active', $receivedAt);
                    """;
                insert.Parameters.AddWithValue("$medicineId", medicineId);
                insert.Parameters.AddWithValue("$batchNumber", batchNumber.Trim());
                insert.Parameters.AddWithValue("$expiry",
                    expiryDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                insert.Parameters.AddWithValue("$cost", costPricePerBaseUnit);
                insert.Parameters.AddWithValue("$quantity", quantity);
                insert.Parameters.AddWithValue("$shelf", shelfLocation.Trim());
                insert.Parameters.AddWithValue("$receivedAt", now);
                await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                await using var getId = connection.CreateCommand();
                getId.Transaction = transaction;
                getId.CommandText = "SELECT last_insert_rowid();";
                batchId = (long)(await getId.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Batch insert did not return an identifier."));
                balanceAfter = quantity;
            }
        }

        await InsertMovementAsync(connection, transaction, medicineId, batchId, "RECEIVE_GRN", quantity,
            balanceAfter, grnNumber, $"Received {packCount} packs ({unitsPerPack} base units per pack).",
            userId, now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return batchId;
    }

    public async Task<IReadOnlyList<BatchAllocation>> DispenseAsync(
        long medicineId,
        int quantityInBaseUnits,
        string invoiceNumber,
        long userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(invoiceNumber);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantityInBaseUnits);

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        await EnsureMedicineActiveAsync(connection, transaction, medicineId, cancellationToken).ConfigureAwait(false);
        var allocations = await FefoAllocator.AllocateAsync(connection, transaction, medicineId,
            quantityInBaseUnits, DateOnly.FromDateTime(DateTime.UtcNow), cancellationToken).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow.ToString("O");

        foreach (var allocation in allocations)
        {
            int balanceAfter;
            await using (var update = connection.CreateCommand())
            {
                update.Transaction = transaction;
                update.CommandText = """
                    UPDATE MedicineBatches
                    SET QuantityRemaining = QuantityRemaining - $quantity,
                        Status = CASE WHEN QuantityRemaining - $quantity = 0 THEN 'Depleted' ELSE Status END
                    WHERE Id = $batchId AND Status = 'Active' AND QuantityRemaining >= $quantity
                      AND ExpiryDate > $today;
                    """;
                update.Parameters.AddWithValue("$quantity", allocation.Quantity);
                update.Parameters.AddWithValue("$batchId", allocation.BatchId);
                update.Parameters.AddWithValue("$today",
                    DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                var rowsUpdated = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                if (rowsUpdated != 1)
                {
                    throw new InvalidOperationException(
                        $"Batch {allocation.BatchId} changed while the dispense was being committed.");
                }
            }

            await using (var balanceQuery = connection.CreateCommand())
            {
                balanceQuery.Transaction = transaction;
                balanceQuery.CommandText = "SELECT QuantityRemaining FROM MedicineBatches WHERE Id = $batchId;";
                balanceQuery.Parameters.AddWithValue("$batchId", allocation.BatchId);
                balanceAfter = Convert.ToInt32(
                    await balanceQuery.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    CultureInfo.InvariantCulture);
            }

            await InsertMovementAsync(connection, transaction, medicineId, allocation.BatchId, "SALE_DISPENSE",
                -allocation.Quantity, balanceAfter, invoiceNumber, "FEFO sale dispense.", userId, now,
                cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return allocations;
    }

    public async Task<long> GetAvailableStockAsync(
        long medicineId,
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT COALESCE(SUM(QuantityRemaining), 0)
            FROM MedicineBatches
            WHERE MedicineId = $medicineId
              AND Status = 'Active'
              AND QuantityRemaining > 0
              AND ExpiryDate > $today;
            """;
        command.Parameters.AddWithValue("$medicineId", medicineId);
        command.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyList<ExpiringBatch>> GetExpiryAlertsAsync(
        int horizonDays,
        CancellationToken cancellationToken = default)
    {
        if (horizonDays is not (30 or 60 or 90))
        {
            throw new ArgumentOutOfRangeException(nameof(horizonDays), "Horizon must be 30, 60, or 90 days.");
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var endDate = today.AddDays(horizonDays);
        var results = new List<ExpiringBatch>();
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT b.Id, b.MedicineId, m.GenericName || ' ' || m.Strength, b.BatchNumber,
                   b.ExpiryDate, b.QuantityRemaining
            FROM MedicineBatches b
            JOIN Medicines m ON m.Id = b.MedicineId
            WHERE b.QuantityRemaining > 0
              AND ((b.ExpiryDate <= $today) OR
                   (b.Status = 'Active' AND b.ExpiryDate > $today AND b.ExpiryDate <= $endDate))
            ORDER BY b.ExpiryDate ASC, b.ReceivedAt ASC;
            """;
        command.Parameters.AddWithValue("$today", today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        command.Parameters.AddWithValue("$endDate", endDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var expiry = DateOnly.ParseExact(reader.GetString(4), "yyyy-MM-dd", CultureInfo.InvariantCulture);
            results.Add(new ExpiringBatch(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2),
                reader.GetString(3), expiry, reader.GetInt32(5), expiry.DayNumber - today.DayNumber));
        }

        return results;
    }

    public async Task QuarantineBatchAsync(
        string batchNumber,
        string reason,
        long userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(batchNumber);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        long batchId;
        long medicineId;
        int balance;
        await using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT Id, MedicineId, QuantityRemaining
                FROM MedicineBatches
                WHERE BatchNumber = $batchNumber AND Status <> 'Quarantined';
                """;
            find.Parameters.AddWithValue("$batchNumber", batchNumber.Trim());
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Active batch '{batchNumber}' was not found.");
            }

            batchId = reader.GetInt64(0);
            medicineId = reader.GetInt64(1);
            balance = reader.GetInt32(2);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException(
                    $"Batch number '{batchNumber}' matches multiple medicines; specify an unambiguous batch.");
            }
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE MedicineBatches SET Status = 'Quarantined' WHERE Id = $id;";
            update.Parameters.AddWithValue("$id", batchId);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertMovementAsync(connection, transaction, medicineId, batchId, "QUARANTINE", 0, balance,
            batchNumber, reason.Trim(), userId, DateTimeOffset.UtcNow.ToString("O"), cancellationToken)
            .ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task AdjustBatchCountAsync(
        long batchId,
        int physicalCount,
        StockAdjustmentReason reason,
        long userId,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(physicalCount);
        if (!Enum.IsDefined(reason))
        {
            throw new ArgumentOutOfRangeException(nameof(reason));
        }

        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await using var transaction = await BeginTransactionAsync(connection, cancellationToken).ConfigureAwait(false);
        long medicineId;
        int current;
        string status;
        string batchNumber;
        string expiry;
        await using (var find = connection.CreateCommand())
        {
            find.Transaction = transaction;
            find.CommandText = """
                SELECT MedicineId, QuantityRemaining, Status, BatchNumber, ExpiryDate
                FROM MedicineBatches WHERE Id = $id;
                """;
            find.Parameters.AddWithValue("$id", batchId);
            await using var reader = await find.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Batch {batchId} was not found.");
            }
            medicineId = reader.GetInt64(0);
            current = reader.GetInt32(1);
            status = reader.GetString(2);
            batchNumber = reader.GetString(3);
            expiry = reader.GetString(4);
        }

        var delta = checked(physicalCount - current);
        if (delta == 0)
        {
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return;
        }

        var batchIsBlocked = status == nameof(BatchStatus.Quarantined)
            || status == nameof(BatchStatus.Expired);
        if (delta > 0 && (batchIsBlocked
            || DateOnly.ParseExact(expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                <= DateOnly.FromDateTime(DateTime.UtcNow)))
        {
            throw new InvalidOperationException("Cannot add physical stock to an expired or quarantined batch.");
        }

        if (delta > 0 && reason != StockAdjustmentReason.CountCorrection)
        {
            throw new InvalidOperationException("Only CountCorrection may increase a batch's physical count.");
        }

        var movementType = delta > 0
            ? "ADJUSTMENT_ADD"
            : reason == StockAdjustmentReason.SupplierReturn ? "RETURN_SUPPLIER" : "ADJUSTMENT_SUB";
        var newStatus = status;
        if (reason == StockAdjustmentReason.Expired)
        {
            newStatus = nameof(BatchStatus.Expired);
        }
        else if (!batchIsBlocked)
        {
            newStatus = physicalCount == 0
                ? nameof(BatchStatus.Depleted)
                : status == nameof(BatchStatus.Depleted) ? nameof(BatchStatus.Active) : status;
        }

        if (newStatus == nameof(BatchStatus.Active)
            && DateOnly.ParseExact(expiry, "yyyy-MM-dd", CultureInfo.InvariantCulture)
                <= DateOnly.FromDateTime(DateTime.UtcNow))
        {
            newStatus = nameof(BatchStatus.Expired);
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE MedicineBatches
                SET QuantityRemaining = $quantity, Status = $status
                WHERE Id = $id;
                """;
            update.Parameters.AddWithValue("$quantity", physicalCount);
            update.Parameters.AddWithValue("$status", newStatus);
            update.Parameters.AddWithValue("$id", batchId);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await InsertMovementAsync(connection, transaction, medicineId, batchId, movementType, delta, physicalCount,
            batchNumber, $"Physical count adjustment: {reason}.", userId, DateTimeOffset.UtcNow.ToString("O"),
            cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken) =>
        SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken);

    private static async Task EnsureMedicineActiveAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long medicineId,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT IsActive FROM Medicines WHERE Id = $medicineId;";
        command.Parameters.AddWithValue("$medicineId", medicineId);
        var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null)
        {
            throw new KeyNotFoundException($"Medicine {medicineId} was not found.");
        }

        if (Convert.ToInt32(result, CultureInfo.InvariantCulture) != 1)
        {
            throw new InvalidOperationException($"Medicine {medicineId} is inactive and cannot be dispensed.");
        }
    }

    private static async Task<SqliteTransaction> BeginTransactionAsync(
        SqliteConnection connection,
        CancellationToken cancellationToken) =>
        (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

    private static async Task InsertMovementAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long medicineId,
        long batchId,
        string movementType,
        int quantityDelta,
        int balanceAfter,
        string referenceNumber,
        string reasonNote,
        long userId,
        string createdAt,
        CancellationToken cancellationToken)
    {
        await using var movement = connection.CreateCommand();
        movement.Transaction = transaction;
        movement.CommandText = """
            INSERT INTO StockMovements
                (MedicineId, BatchId, MovementType, QuantityDelta, BalanceAfter,
                 ReferenceNumber, ReasonNote, UserId, CreatedAt)
            VALUES
                ($medicineId, $batchId, $movementType, $delta, $balance,
                 $reference, $reason, $userId, $createdAt);
            """;
        movement.Parameters.AddWithValue("$medicineId", medicineId);
        movement.Parameters.AddWithValue("$batchId", batchId);
        movement.Parameters.AddWithValue("$movementType", movementType);
        movement.Parameters.AddWithValue("$delta", quantityDelta);
        movement.Parameters.AddWithValue("$balance", balanceAfter);
        movement.Parameters.AddWithValue("$reference", referenceNumber);
        movement.Parameters.AddWithValue("$reason", reasonNote);
        movement.Parameters.AddWithValue("$userId", userId);
        movement.Parameters.AddWithValue("$createdAt", createdAt);
        await movement.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
