using System.Globalization;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class MedicineCatalogService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<IReadOnlyList<MedicineRecord>> SearchMedicinesAsync(
        string? query = null,
        bool includeInactive = false,
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var pattern = string.IsNullOrWhiteSpace(query) ? "%" : $"%{query.Trim()}%";
        var results = new List<MedicineRecord>();

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.Id, m.Barcode, m.GenericName, m.BrandName, m.Strength, m.DosageForm,
                   m.BaseUnit, m.PackUnit, m.UnitsPerPack, m.SellingPricePerBaseUnit,
                   m.IsPrescriptionRequired, m.IsVatExempt, m.ReorderLevelInBaseUnits, m.IsActive,
                   COALESCE((
                       SELECT SUM(b.QuantityRemaining)
                       FROM MedicineBatches b
                       WHERE b.MedicineId = m.Id
                         AND b.Status = 'Active'
                         AND b.QuantityRemaining > 0
                         AND b.ExpiryDate > $today
                   ), 0) AS AvailableStock,
                   (
                       SELECT MIN(b.ExpiryDate)
                       FROM MedicineBatches b
                       WHERE b.MedicineId = m.Id
                         AND b.Status = 'Active'
                         AND b.QuantityRemaining > 0
                         AND b.ExpiryDate > $today
                   ) AS EarliestExpiry
            FROM Medicines m
            WHERE ($includeInactive = 1 OR m.IsActive = 1)
              AND (m.GenericName LIKE $pattern
                   OR m.BrandName LIKE $pattern
                   OR COALESCE(m.Barcode, '') LIKE $pattern
                   OR m.Strength LIKE $pattern)
            ORDER BY m.GenericName ASC, m.BrandName ASC, m.Strength ASC;
            """;
        command.Parameters.AddWithValue("$today", today);
        command.Parameters.AddWithValue("$includeInactive", includeInactive ? 1 : 0);
        command.Parameters.AddWithValue("$pattern", pattern);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadMedicine(reader));
        }

        return results;
    }

    public async Task<MedicineRecord?> GetByBarcodeAsync(
        string barcode,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(barcode))
        {
            return null;
        }

        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT m.Id, m.Barcode, m.GenericName, m.BrandName, m.Strength, m.DosageForm,
                   m.BaseUnit, m.PackUnit, m.UnitsPerPack, m.SellingPricePerBaseUnit,
                   m.IsPrescriptionRequired, m.IsVatExempt, m.ReorderLevelInBaseUnits, m.IsActive,
                   COALESCE((
                       SELECT SUM(b.QuantityRemaining)
                       FROM MedicineBatches b
                       WHERE b.MedicineId = m.Id
                         AND b.Status = 'Active'
                         AND b.QuantityRemaining > 0
                         AND b.ExpiryDate > $today
                   ), 0) AS AvailableStock,
                   (
                       SELECT MIN(b.ExpiryDate)
                       FROM MedicineBatches b
                       WHERE b.MedicineId = m.Id
                         AND b.Status = 'Active'
                         AND b.QuantityRemaining > 0
                         AND b.ExpiryDate > $today
                   ) AS EarliestExpiry
            FROM Medicines m
            WHERE m.Barcode = $barcode AND m.IsActive = 1;
            """;
        command.Parameters.AddWithValue("$today", today);
        command.Parameters.AddWithValue("$barcode", barcode.Trim());

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadMedicine(reader)
            : null;
    }

    public async Task<long> CreateMedicineAsync(
        MedicineUpsertRequest request,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        ValidateMedicine(request);
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        long id;
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO Medicines
                    (Barcode, GenericName, BrandName, Strength, DosageForm, BaseUnit, PackUnit,
                     UnitsPerPack, SellingPricePerBaseUnit, IsPrescriptionRequired, IsVatExempt,
                     ReorderLevelInBaseUnits, IsActive)
                VALUES
                    ($barcode, $generic, $brand, $strength, $dosage, $baseUnit, $packUnit,
                     $unitsPerPack, $price, $rx, $vatExempt, $reorder, $active);
                SELECT last_insert_rowid();
                """;
            BindMedicineParams(insert, request);
            id = Convert.ToInt64(
                await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        await AuthService.WriteAuditAsync(connection, transaction, actorUserId, "MEDICINE_CREATE",
            $"Created medicine #{id}: {request.GenericName} ({request.BrandName}) {request.Strength}.",
            now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return id;
    }

    public async Task UpdateMedicineAsync(
        long id,
        MedicineUpsertRequest request,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        ValidateMedicine(request);
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = """
                UPDATE Medicines
                SET Barcode = $barcode,
                    GenericName = $generic,
                    BrandName = $brand,
                    Strength = $strength,
                    DosageForm = $dosage,
                    BaseUnit = $baseUnit,
                    PackUnit = $packUnit,
                    UnitsPerPack = $unitsPerPack,
                    SellingPricePerBaseUnit = $price,
                    IsPrescriptionRequired = $rx,
                    IsVatExempt = $vatExempt,
                    ReorderLevelInBaseUnits = $reorder,
                    IsActive = $active
                WHERE Id = $id;
                """;
            update.Parameters.AddWithValue("$id", id);
            BindMedicineParams(update, request);
            var rows = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows != 1)
            {
                throw new KeyNotFoundException($"Medicine {id} was not found.");
            }
        }

        await AuthService.WriteAuditAsync(connection, transaction, actorUserId, "MEDICINE_UPDATE",
            $"Updated medicine #{id}: {request.GenericName} ({request.BrandName}) price={request.SellingPricePerBaseUnit:F2}.",
            now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<MedicineBatchRecord>> ListBatchesAsync(
        long medicineId,
        CancellationToken cancellationToken = default)
    {
        var results = new List<MedicineBatchRecord>();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, MedicineId, BatchNumber, ExpiryDate, CostPricePerBaseUnit,
                   QuantityReceived, QuantityRemaining, ShelfLocation, Status, ReceivedAt
            FROM MedicineBatches
            WHERE MedicineId = $medicineId
            ORDER BY ExpiryDate ASC, ReceivedAt ASC;
            """;
        command.Parameters.AddWithValue("$medicineId", medicineId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new MedicineBatchRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                DateOnly.ParseExact(reader.GetString(3), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                reader.GetDecimal(4),
                reader.GetInt32(5),
                reader.GetInt32(6),
                reader.GetString(7),
                Enum.Parse<BatchStatus>(reader.GetString(8), ignoreCase: true),
                reader.GetString(9)));
        }

        return results;
    }

    public async Task<IReadOnlyList<StockMovementRecord>> ListStockMovementsAsync(
        long? medicineId = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var results = new List<StockMovementRecord>();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT sm.Id, sm.MedicineId, m.GenericName || ' ' || m.Strength,
                   sm.BatchId, b.BatchNumber, sm.MovementType, sm.QuantityDelta,
                   sm.BalanceAfter, sm.ReferenceNumber, sm.ReasonNote,
                   sm.UserId, u.Username, sm.CreatedAt
            FROM StockMovements sm
            JOIN Medicines m ON m.Id = sm.MedicineId
            JOIN MedicineBatches b ON b.Id = sm.BatchId
            JOIN Users u ON u.Id = sm.UserId
            WHERE ($medicineId IS NULL OR sm.MedicineId = $medicineId)
            ORDER BY sm.Id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$medicineId", medicineId.HasValue ? medicineId.Value : DBNull.Value);
        command.Parameters.AddWithValue("$limit", safeLimit);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new StockMovementRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetInt64(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetInt32(7),
                reader.GetString(8),
                reader.GetString(9),
                reader.GetInt64(10),
                reader.GetString(11),
                reader.GetString(12)));
        }

        return results;
    }

    private static void ValidateMedicine(MedicineUpsertRequest request)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(request.GenericName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BrandName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Strength);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.BaseUnit);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.PackUnit);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.UnitsPerPack);
        ArgumentOutOfRangeException.ThrowIfNegative(request.SellingPricePerBaseUnit);
        ArgumentOutOfRangeException.ThrowIfNegative(request.ReorderLevelInBaseUnits);
        if (request.DosageForm is not ("Tablet" or "Capsule" or "Syrup" or "Vial"))
        {
            throw new ArgumentException("DosageForm must be Tablet, Capsule, Syrup, or Vial.");
        }
    }

    private static void BindMedicineParams(SqliteCommand cmd, MedicineUpsertRequest request)
    {
        var barcode = string.IsNullOrWhiteSpace(request.Barcode) ? null : request.Barcode.Trim();
        cmd.Parameters.AddWithValue("$barcode", (object?)barcode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$generic", request.GenericName.Trim());
        cmd.Parameters.AddWithValue("$brand", request.BrandName.Trim());
        cmd.Parameters.AddWithValue("$strength", request.Strength.Trim());
        cmd.Parameters.AddWithValue("$dosage", request.DosageForm);
        cmd.Parameters.AddWithValue("$baseUnit", request.BaseUnit.Trim());
        cmd.Parameters.AddWithValue("$packUnit", request.PackUnit.Trim());
        cmd.Parameters.AddWithValue("$unitsPerPack", request.UnitsPerPack);
        cmd.Parameters.AddWithValue("$price", request.SellingPricePerBaseUnit);
        cmd.Parameters.AddWithValue("$rx", request.IsPrescriptionRequired ? 1 : 0);
        cmd.Parameters.AddWithValue("$vatExempt", request.IsVatExempt ? 1 : 0);
        cmd.Parameters.AddWithValue("$reorder", request.ReorderLevelInBaseUnits);
        cmd.Parameters.AddWithValue("$active", request.IsActive ? 1 : 0);
    }

    private static MedicineRecord ReadMedicine(SqliteDataReader reader) =>
        new(
            Id: reader.GetInt64(0),
            Barcode: reader.IsDBNull(1) ? null : reader.GetString(1),
            GenericName: reader.GetString(2),
            BrandName: reader.GetString(3),
            Strength: reader.GetString(4),
            DosageForm: reader.GetString(5),
            BaseUnit: reader.GetString(6),
            PackUnit: reader.GetString(7),
            UnitsPerPack: reader.GetInt32(8),
            SellingPricePerBaseUnit: reader.GetDecimal(9),
            IsPrescriptionRequired: reader.GetInt32(10) == 1,
            IsVatExempt: reader.GetInt32(11) == 1,
            ReorderLevelInBaseUnits: reader.GetInt32(12),
            IsActive: reader.GetInt32(13) == 1,
            AvailableStock: reader.GetInt64(14),
            EarliestExpiry: reader.IsDBNull(15) ? null : reader.GetString(15));
}
