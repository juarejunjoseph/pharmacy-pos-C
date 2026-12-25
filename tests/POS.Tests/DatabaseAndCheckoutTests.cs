using Microsoft.Data.Sqlite;
using POS.Data;
using POS.Shared;
using Xunit;

namespace POS.Tests;

public sealed class DatabaseAndCheckoutTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly string _connStr;

    public DatabaseAndCheckoutTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"pharmacy-pos-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "test.db");
        _connStr = new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString();
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task CoreModeCheckout_LogsManualInvoiceWithoutAdvancingBirCounters()
    {
        await DatabaseInitializer.InitializeAsync(_connStr, "StrongAdminPass123!");
        var admin = await new AuthService(_connStr).AuthenticateAsync("admin", "StrongAdminPass123!");
        Assert.NotNull(admin);
        Assert.True(PasswordHasher.Verify("StrongAdminPass123!", PasswordHasher.Hash("StrongAdminPass123!")));
        Assert.False(PasswordHasher.Verify("WrongPassword!", PasswordHasher.Hash("StrongAdminPass123!")));

        var catalog = new MedicineCatalogService(_connStr);
        var inventory = new InventoryService(_connStr);
        var medId = await catalog.CreateMedicineAsync(new MedicineUpsertRequest(
            "BAR-001", "Paracetamol", "Biogesic", "500mg", "Tablet", "Tablet", "Box",
            100, 10m, false, false, 10), admin!.Id);
        await inventory.ReceiveGoodsAsync(medId, "LOT-1", DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(12),
            1, 100, 4m, "A1", "GRN-1", admin.Id);

        var checkout = new CheckoutService(_connStr);
        var order = await checkout.CreateOrderAsync(new CheckoutRequest(
            Items: [new CheckoutItemRequest(medId, 5)],
            ManualInvoiceNumber: "BOOKLET-00123",
            PaymentMethod: PaymentMethod.Cash,
            AmountTendered: 100m), admin.Id);

        Assert.StartsWith("ORD-", order.InvoiceNumber);
        Assert.Equal("BOOKLET-00123", order.ManualInvoiceNumber);
        Assert.Null(order.BirInvoiceSequence);
        Assert.Equal(50m, order.TotalAmount);
        Assert.Equal(50m, order.ChangeGiven);
        Assert.Equal(95, await inventory.GetAvailableStockAsync(medId));

        var settings = await new SettingsService(_connStr).GetSettingsAsync();
        Assert.False(settings.BirPosModeEnabled);
        Assert.Equal(0, settings.BirLastInvoiceSequence);
        Assert.Equal(0m, settings.BirAccumulatingGrandTotal);
    }

    [Fact]
    public async Task BirMode_IncrementsSequenceGrandTotalSupportsVoidReprintReadingAndBackup()
    {
        await DatabaseInitializer.InitializeAsync(_connStr, "StrongAdminPass123!");
        var auth = new AuthService(_connStr);
        var admin = (await auth.AuthenticateAsync("admin", "StrongAdminPass123!"))!;

        var settingsSvc = new SettingsService(_connStr);
        var current = await settingsSvc.GetSettingsAsync();
        await settingsSvc.SaveSettingsAsync(current with
        {
            BirPosModeEnabled = true,
            BirMinNumber = "MIN-12345",
            BirPtuNumber = "PTU-67890",
            BirAccreditationNumber = "ACC-001"
        }, admin.Id);

        var catalog = new MedicineCatalogService(_connStr);
        var inventory = new InventoryService(_connStr);
        var medId = await catalog.CreateMedicineAsync(new MedicineUpsertRequest(
            "BAR-002", "Amoxicillin", "Amoxil", "500mg", "Capsule", "Capsule", "Box",
            50, 11.20m, true, false, 10), admin.Id);
        await inventory.ReceiveGoodsAsync(medId, "LOT-2", DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(12),
            1, 50, 5m, "B1", "GRN-2", admin.Id);

        var checkout = new CheckoutService(_connStr);
        var order1 = await checkout.CreateOrderAsync(new CheckoutRequest(
            [new CheckoutItemRequest(medId, 10)], PaymentMethod: PaymentMethod.Cash, AmountTendered: 200m), admin.Id);
        Assert.Equal("SI-00000001", order1.InvoiceNumber);
        Assert.Equal(1, order1.BirInvoiceSequence);

        // Settings save must NEVER reset BIR sequence/grand total
        var refreshedSettings = await settingsSvc.GetSettingsAsync();
        await settingsSvc.SaveSettingsAsync(refreshedSettings with
        {
            BirLastInvoiceSequence = 0,
            BirAccumulatingGrandTotal = 0m
        }, admin.Id);
        var afterSave = await settingsSvc.GetSettingsAsync();
        Assert.Equal(1, afterSave.BirLastInvoiceSequence);
        Assert.Equal(112.00m, afterSave.BirAccumulatingGrandTotal);

        // Reprint tracking
        var reprinted = await checkout.RecordReprintAsync(order1.Id, admin.Id);
        Assert.Equal(1, reprinted.ReprintCount);

        // Void restores FEFO stock
        Assert.Equal(40, await inventory.GetAvailableStockAsync(medId));
        var voided = await checkout.VoidOrderAsync(order1.Id, "Wrong item", admin.Id);
        Assert.Equal(OrderStatus.Voided, voided.OrderStatus);
        Assert.Equal(50, await inventory.GetAvailableStockAsync(medId));

        // Immutability triggers reject DELETE on Orders & AuditLog
        await using (var conn = new SqliteConnection(_connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Orders;";
            await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
        }

        // Z-Reading and e-Journal export
        var reporting = new BirReportingService(_connStr);
        var zReading = await reporting.GenerateReadingAsync(ReadingType.ZReading, admin.Id);
        Assert.Contains("Z-READING", zReading.RawTextSnapshot);
        var ejournal = await reporting.ExportDailyEJournalTextAsync(DateOnly.FromDateTime(DateTime.UtcNow));
        Assert.Contains("SI-00000001", ejournal);
        Assert.Contains("VOID", ejournal);

        // Online SQLite backup
        var backupPath = Path.Combine(_tempDir, "backup.db");
        await DatabaseInitializer.BackupDatabaseAsync(_connStr, backupPath);
        Assert.True(File.Exists(backupPath));
        Assert.True(await DatabaseInitializer.IsInitializedAsync(
            new SqliteConnectionStringBuilder { DataSource = backupPath, Pooling = false }.ToString()));
    }
}
