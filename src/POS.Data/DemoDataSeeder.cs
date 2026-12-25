using Microsoft.Data.Sqlite;

namespace POS.Data;

public static class DemoDataSeeder
{
    public static async Task<long?> SeedIfDatabaseIsEmptyAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        long medicineId;
        long adminId;
        bool batchExists;
        bool demoMedicineExists;
        await using (var connection =
                     await SqliteConnectionFactory.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false))
        await using (var transaction =
                     (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            await using (var lookupDemoMedicine = connection.CreateCommand())
            {
                lookupDemoMedicine.Transaction = transaction;
                lookupDemoMedicine.CommandText = "SELECT Id FROM Medicines WHERE Barcode = 'DEMO-PARA-500';";
                var existingId = await lookupDemoMedicine.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                demoMedicineExists = existingId is not null;
                medicineId = demoMedicineExists
                    ? Convert.ToInt64(existingId, System.Globalization.CultureInfo.InvariantCulture)
                    : 0;
            }

            if (!demoMedicineExists)
            {
                await using var medicineCount = connection.CreateCommand();
                medicineCount.Transaction = transaction;
                medicineCount.CommandText = "SELECT COUNT(*) FROM Medicines;";
                var hasExistingMedicines = Convert.ToInt64(
                    await medicineCount.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture) > 0;
                if (hasExistingMedicines)
                {
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return null;
                }

                await using var insertMedicine = connection.CreateCommand();
                insertMedicine.Transaction = transaction;
                insertMedicine.CommandText = """
                    INSERT INTO Medicines
                        (Barcode, GenericName, BrandName, Strength, DosageForm, BaseUnit, PackUnit,
                         UnitsPerPack, SellingPricePerBaseUnit, IsPrescriptionRequired,
                         ReorderLevelInBaseUnits, IsActive)
                    VALUES
                        ('DEMO-PARA-500', 'Paracetamol', 'Demo Brand', '500mg', 'Tablet', 'Tablet',
                         'Box', 100, 0.10, 0, 100, 1);
                    """;
                await insertMedicine.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

                await using var getMedicineId = connection.CreateCommand();
                getMedicineId.Transaction = transaction;
                getMedicineId.CommandText = "SELECT last_insert_rowid();";
                medicineId = Convert.ToInt64(
                    await getMedicineId.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            await using (var lookupAdmin = connection.CreateCommand())
            {
                lookupAdmin.Transaction = transaction;
                lookupAdmin.CommandText = "SELECT Id FROM Users WHERE Username = 'admin' AND Role = 'Admin';";
                adminId = Convert.ToInt64(
                    await lookupAdmin.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("The initial admin user was not created."),
                    System.Globalization.CultureInfo.InvariantCulture);
            }

            await using (var lookupBatch = connection.CreateCommand())
            {
                lookupBatch.Transaction = transaction;
                lookupBatch.CommandText = """
                    SELECT EXISTS (
                        SELECT 1 FROM MedicineBatches
                        WHERE MedicineId = $medicineId AND BatchNumber = 'DEMO-LOT-001'
                    );
                    """;
                lookupBatch.Parameters.AddWithValue("$medicineId", medicineId);
                batchExists = Convert.ToInt32(
                    await lookupBatch.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                    System.Globalization.CultureInfo.InvariantCulture) == 1;
            }

            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }

        var inventory = new InventoryService(connectionString);
        if (!batchExists)
        {
            await inventory.ReceiveGoodsAsync(
                medicineId,
                "DEMO-LOT-001",
                DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(18),
                packCount: 5,
                unitsPerPack: 100,
                costPricePerBaseUnit: 0.04m,
                shelfLocation: "DEMO-A1",
                grnNumber: "DEMO-GRN-001",
                userId: adminId,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }

        return await inventory.GetAvailableStockAsync(medicineId, cancellationToken).ConfigureAwait(false);
    }
}
