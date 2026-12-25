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
    public async Task CoreMode_CashierQueuesUnpaid_AdminTendersChangesBillsAndCompletes_WithoutDoubleCounting()
    {
        await DatabaseInitializer.InitializeAsync(_connStr, "StrongAdminPass123!");
        var auth = new AuthService(_connStr);
        var admin = await auth.AuthenticateAsync("admin", "StrongAdminPass123!");
        Assert.NotNull(admin);
        var cashier = await auth.CreateUserAsync("cashier1", "CashierPass123!", UserRole.Cashier, admin!.Id);

        Assert.True(PasswordHasher.Verify("StrongAdminPass123!", PasswordHasher.Hash("StrongAdminPass123!")));
        Assert.False(PasswordHasher.Verify("WrongPassword!", PasswordHasher.Hash("StrongAdminPass123!")));

        var catalog = new MedicineCatalogService(_connStr);
        var inventory = new InventoryService(_connStr);
        var medId = await catalog.CreateMedicineAsync(new MedicineUpsertRequest(
            "BAR-001", "Paracetamol", "Biogesic", "500mg", "Tablet", "Tablet", "Box",
            100, 10m, false, false, 10), admin.Id);
        await inventory.ReceiveGoodsAsync(medId, "LOT-1", DateOnly.FromDateTime(DateTime.UtcNow).AddMonths(12),
            1, 100, 4m, "A1", "GRN-1", admin.Id);

        var checkout = new CheckoutService(_connStr);
        // Cashier sends order to queue unpaid
        var queued = await checkout.CreateOrderAsync(new CheckoutRequest(
            Items: [new CheckoutItemRequest(medId, 5)],
            PayImmediately: false), cashier.Id);

        Assert.StartsWith("ORD-", queued.InvoiceNumber);
        Assert.Equal(PaymentStatus.Unpaid, queued.PaymentStatus);
        Assert.Equal(OrderStatus.Pending, queued.OrderStatus);
        Assert.Null(queued.BirInvoiceSequence);
        Assert.Equal(50m, queued.TotalAmount);
        Assert.Equal(0m, queued.AmountTendered);
        Assert.Equal(95, await inventory.GetAvailableStockAsync(medId));

        // Unpaid order cannot be marked Completed directly
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            checkout.UpdateQueueStatusAsync(queued.Id, OrderStatus.Completed, admin.Id));

        var reporting = new BirReportingService(_connStr);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var beforePay = await reporting.GetDailySalesSummaryAsync(today);
        Assert.Equal(0, beforePay.CompletedCount);
        Assert.Equal(0m, beforePay.NetSales);

        // Admin accepts payment (PHP 100 bill for PHP 50 total)
        var paid = await checkout.TenderOrderAsync(queued.Id, new TenderOrderRequest(
            PaymentMethod.Cash, 100m, ManualInvoiceNumber: "BOOKLET-00123", CompleteImmediately: false), admin.Id);
        Assert.Equal(PaymentStatus.Paid, paid.PaymentStatus);
        Assert.Equal(OrderStatus.ReadyForPickup, paid.OrderStatus);
        Assert.Equal(100m, paid.AmountTendered);
        Assert.Equal(50m, paid.ChangeGiven);
        Assert.Equal("BOOKLET-00123", paid.ManualInvoiceNumber);

        // Admin changes bills (client hands PHP 500 instead of PHP 100) and completes
        var changed = await checkout.TenderOrderAsync(queued.Id, new TenderOrderRequest(
            PaymentMethod.Cash, 500m, CompleteImmediately: true), admin.Id);
        Assert.Equal(PaymentStatus.Paid, changed.PaymentStatus);
        Assert.Equal(OrderStatus.Completed, changed.OrderStatus);
        Assert.Equal(500m, changed.AmountTendered);
        Assert.Equal(450m, changed.ChangeGiven);

        // Verify NO double counting in Daily Sales Summary (append-only Payments has 2 rows!)
        var afterPay = await reporting.GetDailySalesSummaryAsync(today);
        Assert.Equal(1, afterPay.CompletedCount);
        Assert.Equal(50m, afterPay.NetSales);
        Assert.Equal(50m, afterPay.CashTotal);

        var settings = await new SettingsService(_connStr).GetSettingsAsync();
        Assert.False(settings.BirPosModeEnabled);
        Assert.Equal(0, settings.BirLastInvoiceSequence);
        Assert.Equal(0m, settings.BirAccumulatingGrandTotal);
        Assert.NotNull(settings.ShortcutKeys);
        Assert.Equal(12, settings.ShortcutKeys!.Count);
        Assert.Equal("FocusBarcode", settings.ShortcutKeys["F1"]);
        Assert.Equal("SubmitOrComplete", settings.ShortcutKeys["F12"]);

        // Admin remaps shortcuts; invalid action falls back safely to default
        var customMap = new Dictionary<string, string>(settings.ShortcutKeys)
        {
            ["F2"] = "ChangeQty",
            ["F3"] = "INVALID_ACTION"
        };
        var saved = await new SettingsService(_connStr).SaveSettingsAsync(settings with { ShortcutKeys = customMap }, admin.Id);
        Assert.Equal("ChangeQty", saved.ShortcutKeys!["F2"]);
        Assert.Equal("ChangeQty", saved.ShortcutKeys!["F3"]); // invalid fell back to default F3=ChangeQty
    }

    [Fact]
    public async Task BirMode_AssignsSiOnlyOnTender_SupportsVoidReprintReadingAndBackup()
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
        // Queued unpaid order does NOT consume BIR SI sequence yet
        var queued = await checkout.CreateOrderAsync(new CheckoutRequest(
            [new CheckoutItemRequest(medId, 10)], PayImmediately: false), admin.Id);
        Assert.StartsWith("ORD-", queued.InvoiceNumber);
        Assert.Null(queued.BirInvoiceSequence);
        Assert.Equal(0, (await settingsSvc.GetSettingsAsync()).BirLastInvoiceSequence);

        // Once Admin tenders payment, BIR assigns SI-00000001 and updates Grand Total
        var order1 = await checkout.TenderOrderAsync(queued.Id,
            new TenderOrderRequest(PaymentMethod.Cash, 200m, CompleteImmediately: false), admin.Id);
        Assert.Equal("SI-00000001", order1.InvoiceNumber);
        Assert.Equal(1, order1.BirInvoiceSequence);
        Assert.Equal(88m, order1.ChangeGiven);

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

        // Immutability triggers reject DELETE on Orders & Payments
        await using (var conn = new SqliteConnection(_connStr))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM Orders;";
            await Assert.ThrowsAsync<SqliteException>(() => cmd.ExecuteNonQueryAsync());
            cmd.CommandText = "DELETE FROM Payments;";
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
