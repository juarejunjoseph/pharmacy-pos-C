using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public static class DatabaseInitializer
{
    public static async Task InitializeAsync(
        string connectionString,
        string? initialAdminPassword = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        if (initialAdminPassword is not null && initialAdminPassword.Length < 12)
        {
            throw new ArgumentException("The initial admin password must contain at least 12 characters.",
                nameof(initialAdminPassword));
        }

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS Users (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    PasswordHash TEXT NOT NULL,
                    Role TEXT NOT NULL CHECK (Role IN ('Admin', 'Pharmacist', 'Cashier')),
                    IsActive INTEGER NOT NULL DEFAULT 1 CHECK (IsActive IN (0, 1)),
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Medicines (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    Barcode TEXT UNIQUE,
                    GenericName TEXT NOT NULL,
                    BrandName TEXT NOT NULL,
                    Strength TEXT NOT NULL,
                    DosageForm TEXT NOT NULL CHECK (DosageForm IN ('Tablet', 'Capsule', 'Syrup', 'Vial')),
                    BaseUnit TEXT NOT NULL,
                    PackUnit TEXT NOT NULL,
                    UnitsPerPack INTEGER NOT NULL CHECK (UnitsPerPack > 0),
                    SellingPricePerBaseUnit NUMERIC NOT NULL CHECK (SellingPricePerBaseUnit >= 0),
                    IsPrescriptionRequired INTEGER NOT NULL CHECK (IsPrescriptionRequired IN (0, 1)),
                    IsVatExempt INTEGER NOT NULL DEFAULT 0 CHECK (IsVatExempt IN (0, 1)),
                    ReorderLevelInBaseUnits INTEGER NOT NULL CHECK (ReorderLevelInBaseUnits >= 0),
                    IsActive INTEGER NOT NULL DEFAULT 1 CHECK (IsActive IN (0, 1))
                );

                CREATE TABLE IF NOT EXISTS MedicineBatches (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    MedicineId INTEGER NOT NULL REFERENCES Medicines(Id),
                    BatchNumber TEXT NOT NULL,
                    ExpiryDate TEXT NOT NULL CHECK (length(ExpiryDate) = 10),
                    CostPricePerBaseUnit NUMERIC NOT NULL CHECK (CostPricePerBaseUnit >= 0),
                    QuantityReceived INTEGER NOT NULL CHECK (QuantityReceived >= 0),
                    QuantityRemaining INTEGER NOT NULL CHECK (QuantityRemaining >= 0),
                    ShelfLocation TEXT NOT NULL,
                    Status TEXT NOT NULL CHECK (Status IN ('Active', 'Quarantined', 'Expired', 'Depleted')),
                    ReceivedAt TEXT NOT NULL,
                    UNIQUE (MedicineId, BatchNumber)
                );

                CREATE TABLE IF NOT EXISTS StockMovements (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    MedicineId INTEGER NOT NULL REFERENCES Medicines(Id),
                    BatchId INTEGER NOT NULL REFERENCES MedicineBatches(Id),
                    MovementType TEXT NOT NULL CHECK (MovementType IN (
                        'RECEIVE_GRN', 'SALE_DISPENSE', 'SALE_VOID', 'ADJUSTMENT_ADD',
                        'ADJUSTMENT_SUB', 'RETURN_SUPPLIER', 'QUARANTINE')),
                    QuantityDelta INTEGER NOT NULL,
                    BalanceAfter INTEGER NOT NULL CHECK (BalanceAfter >= 0),
                    ReferenceNumber TEXT NOT NULL,
                    ReasonNote TEXT NOT NULL,
                    UserId INTEGER NOT NULL REFERENCES Users(Id),
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS Orders (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    InvoiceNumber TEXT NOT NULL UNIQUE,
                    ManualInvoiceNumber TEXT NOT NULL DEFAULT '',
                    BirInvoiceSequence INTEGER,
                    QueueNumber INTEGER NOT NULL,
                    PatientName TEXT NOT NULL,
                    DoctorName TEXT NOT NULL,
                    DoctorLicense TEXT NOT NULL,
                    DiscountType TEXT NOT NULL DEFAULT 'None',
                    DiscountIdNumber TEXT NOT NULL DEFAULT '',
                    DiscountHolderName TEXT NOT NULL DEFAULT '',
                    SubtotalAmount NUMERIC NOT NULL CHECK (SubtotalAmount >= 0),
                    DiscountAmount NUMERIC NOT NULL CHECK (DiscountAmount >= 0),
                    VatableSales NUMERIC NOT NULL DEFAULT 0 CHECK (VatableSales >= 0),
                    VatExemptSales NUMERIC NOT NULL DEFAULT 0 CHECK (VatExemptSales >= 0),
                    ZeroRatedSales NUMERIC NOT NULL DEFAULT 0 CHECK (ZeroRatedSales >= 0),
                    VatAmount NUMERIC NOT NULL DEFAULT 0 CHECK (VatAmount >= 0),
                    TotalAmount NUMERIC NOT NULL CHECK (TotalAmount >= 0),
                    PaymentStatus TEXT NOT NULL DEFAULT 'Unpaid' CHECK (PaymentStatus IN ('Unpaid', 'Paid')),
                    OrderStatus TEXT NOT NULL CHECK (OrderStatus IN ('Pending', 'ReadyForPickup', 'Completed', 'Voided')),
                    CashierUserId INTEGER NOT NULL REFERENCES Users(Id),
                    BuyerName TEXT NOT NULL DEFAULT '',
                    BuyerAddress TEXT NOT NULL DEFAULT '',
                    BuyerTin TEXT NOT NULL DEFAULT '',
                    ReprintCount INTEGER NOT NULL DEFAULT 0 CHECK (ReprintCount >= 0),
                    VoidReason TEXT NOT NULL DEFAULT '',
                    VoidedByUserId INTEGER REFERENCES Users(Id),
                    VoidedAt TEXT,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS OrderItems (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    OrderId INTEGER NOT NULL REFERENCES Orders(Id),
                    MedicineId INTEGER NOT NULL REFERENCES Medicines(Id),
                    BatchId INTEGER NOT NULL REFERENCES MedicineBatches(Id),
                    QuantityInBaseUnits INTEGER NOT NULL CHECK (QuantityInBaseUnits > 0),
                    UnitPrice NUMERIC NOT NULL CHECK (UnitPrice >= 0),
                    Subtotal NUMERIC NOT NULL CHECK (Subtotal >= 0)
                );

                CREATE TABLE IF NOT EXISTS Payments (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    OrderId INTEGER NOT NULL REFERENCES Orders(Id),
                    PaymentMethod TEXT NOT NULL CHECK (PaymentMethod IN ('Cash', 'Card', 'EWallet')),
                    AmountTendered NUMERIC NOT NULL CHECK (AmountTendered >= 0),
                    ChangeGiven NUMERIC NOT NULL CHECK (ChangeGiven >= 0),
                    PaidAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS AuditLog (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    UserId INTEGER NOT NULL REFERENCES Users(Id),
                    Action TEXT NOT NULL,
                    Details TEXT NOT NULL,
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS AppSettings (
                    Key TEXT PRIMARY KEY,
                    Value TEXT NOT NULL,
                    UpdatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS ShiftReadings (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    ReadingType TEXT NOT NULL CHECK (ReadingType IN ('XReading', 'ZReading')),
                    BusinessDate TEXT NOT NULL CHECK (length(BusinessDate) = 10),
                    TransactionCount INTEGER NOT NULL,
                    VoidCount INTEGER NOT NULL,
                    GrossSales NUMERIC NOT NULL,
                    DiscountTotal NUMERIC NOT NULL,
                    NetSales NUMERIC NOT NULL,
                    VatableSales NUMERIC NOT NULL,
                    VatExemptSales NUMERIC NOT NULL,
                    ZeroRatedSales NUMERIC NOT NULL,
                    VatAmount NUMERIC NOT NULL,
                    CashTotal NUMERIC NOT NULL,
                    CardTotal NUMERIC NOT NULL,
                    EWalletTotal NUMERIC NOT NULL,
                    BeginningInvoice TEXT NOT NULL,
                    EndingInvoice TEXT NOT NULL,
                    PreviousGrandTotal NUMERIC NOT NULL,
                    NewGrandTotal NUMERIC NOT NULL,
                    ResetCounter INTEGER NOT NULL,
                    RawTextSnapshot TEXT NOT NULL,
                    UserId INTEGER NOT NULL REFERENCES Users(Id),
                    CreatedAt TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS EJournalEntries (
                    Id INTEGER PRIMARY KEY AUTOINCREMENT,
                    BusinessDate TEXT NOT NULL CHECK (length(BusinessDate) = 10),
                    EntryType TEXT NOT NULL,
                    ReferenceNumber TEXT NOT NULL,
                    ContentText TEXT NOT NULL,
                    UserId INTEGER NOT NULL REFERENCES Users(Id),
                    CreatedAt TEXT NOT NULL
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        // Idempotent column migrations for pre-existing starter databases
        await EnsureColumnExistsAsync(connection, transaction, "Medicines", "IsVatExempt",
            "INTEGER NOT NULL DEFAULT 0 CHECK (IsVatExempt IN (0, 1))", cancellationToken).ConfigureAwait(false);

        await EnsureColumnExistsAsync(connection, transaction, "Orders", "ManualInvoiceNumber",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "BirInvoiceSequence",
            "INTEGER", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "DiscountType",
            "TEXT NOT NULL DEFAULT 'None'", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "DiscountIdNumber",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "DiscountHolderName",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VatableSales",
            "NUMERIC NOT NULL DEFAULT 0 CHECK (VatableSales >= 0)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VatExemptSales",
            "NUMERIC NOT NULL DEFAULT 0 CHECK (VatExemptSales >= 0)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "ZeroRatedSales",
            "NUMERIC NOT NULL DEFAULT 0 CHECK (ZeroRatedSales >= 0)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VatAmount",
            "NUMERIC NOT NULL DEFAULT 0 CHECK (VatAmount >= 0)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "BuyerName",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "BuyerAddress",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "BuyerTin",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "ReprintCount",
            "INTEGER NOT NULL DEFAULT 0 CHECK (ReprintCount >= 0)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VoidReason",
            "TEXT NOT NULL DEFAULT ''", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VoidedByUserId",
            "INTEGER REFERENCES Users(Id)", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "VoidedAt",
            "TEXT", cancellationToken).ConfigureAwait(false);
        await EnsureColumnExistsAsync(connection, transaction, "Orders", "PaymentStatus",
            "TEXT NOT NULL DEFAULT 'Unpaid' CHECK (PaymentStatus IN ('Unpaid', 'Paid'))", cancellationToken).ConfigureAwait(false);

        await using (var backfillPaid = connection.CreateCommand())
        {
            backfillPaid.Transaction = transaction;
            backfillPaid.CommandText = """
                UPDATE Orders
                SET PaymentStatus = 'Paid'
                WHERE PaymentStatus = 'Unpaid'
                  AND EXISTS (SELECT 1 FROM Payments p WHERE p.OrderId = Orders.Id);
                """;
            await backfillPaid.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await using (var indexAndTriggers = connection.CreateCommand())
        {
            indexAndTriggers.Transaction = transaction;
            indexAndTriggers.CommandText = """
                CREATE INDEX IF NOT EXISTS IX_Medicines_Barcode ON Medicines(Barcode);
                CREATE INDEX IF NOT EXISTS IX_MedicineBatches_FEFO
                    ON MedicineBatches(MedicineId, Status, ExpiryDate, ReceivedAt);
                CREATE INDEX IF NOT EXISTS IX_MedicineBatches_Expiry ON MedicineBatches(ExpiryDate, Status);
                CREATE INDEX IF NOT EXISTS IX_StockMovements_Medicine_Created
                    ON StockMovements(MedicineId, CreatedAt);
                CREATE INDEX IF NOT EXISTS IX_Orders_Status_Queue ON Orders(OrderStatus, QueueNumber);
                CREATE INDEX IF NOT EXISTS IX_Orders_CreatedAt ON Orders(CreatedAt);
                CREATE INDEX IF NOT EXISTS IX_EJournal_BusinessDate ON EJournalEntries(BusinessDate);

                CREATE TRIGGER IF NOT EXISTS TR_StockMovements_NoUpdate
                BEFORE UPDATE ON StockMovements
                BEGIN
                    SELECT RAISE(ABORT, 'StockMovements is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_StockMovements_NoDelete
                BEFORE DELETE ON StockMovements
                BEGIN
                    SELECT RAISE(ABORT, 'StockMovements is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_Orders_NoDelete
                BEFORE DELETE ON Orders
                BEGIN
                    SELECT RAISE(ABORT, 'Orders cannot be deleted (BIR immutability policy)');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_OrderItems_NoUpdate
                BEFORE UPDATE ON OrderItems
                BEGIN
                    SELECT RAISE(ABORT, 'OrderItems is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_OrderItems_NoDelete
                BEFORE DELETE ON OrderItems
                BEGIN
                    SELECT RAISE(ABORT, 'OrderItems is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_Payments_NoUpdate
                BEFORE UPDATE ON Payments
                BEGIN
                    SELECT RAISE(ABORT, 'Payments is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_Payments_NoDelete
                BEFORE DELETE ON Payments
                BEGIN
                    SELECT RAISE(ABORT, 'Payments is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_AuditLog_NoUpdate
                BEFORE UPDATE ON AuditLog
                BEGIN
                    SELECT RAISE(ABORT, 'AuditLog is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_AuditLog_NoDelete
                BEFORE DELETE ON AuditLog
                BEGIN
                    SELECT RAISE(ABORT, 'AuditLog is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_ShiftReadings_NoUpdate
                BEFORE UPDATE ON ShiftReadings
                BEGIN
                    SELECT RAISE(ABORT, 'ShiftReadings is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_ShiftReadings_NoDelete
                BEFORE DELETE ON ShiftReadings
                BEGIN
                    SELECT RAISE(ABORT, 'ShiftReadings is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_EJournalEntries_NoUpdate
                BEFORE UPDATE ON EJournalEntries
                BEGIN
                    SELECT RAISE(ABORT, 'EJournalEntries is append-only');
                END;

                CREATE TRIGGER IF NOT EXISTS TR_EJournalEntries_NoDelete
                BEFORE DELETE ON EJournalEntries
                BEGIN
                    SELECT RAISE(ABORT, 'EJournalEntries is append-only');
                END;
                """;
            await indexAndTriggers.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await SeedDefaultSettingsAsync(connection, transaction, now, cancellationToken).ConfigureAwait(false);

        string? existingAdminRole;
        await using (var lookup = connection.CreateCommand())
        {
            lookup.Transaction = transaction;
            lookup.CommandText = "SELECT Role FROM Users WHERE Username = 'admin';";
            existingAdminRole = await lookup.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string;
        }

        if (existingAdminRole is not null && existingAdminRole != "Admin")
        {
            throw new InvalidOperationException(
                "The username 'admin' already exists but is not assigned the Admin role.");
        }

        if (existingAdminRole is null)
        {
            if (string.IsNullOrWhiteSpace(initialAdminPassword) || initialAdminPassword.Length < 12)
            {
                throw new ArgumentException(
                    "A first-run admin password of at least 12 characters is required.",
                    nameof(initialAdminPassword));
            }

            await using var seed = connection.CreateCommand();
            seed.Transaction = transaction;
            seed.CommandText = """
                INSERT INTO Users (Username, PasswordHash, Role, IsActive, CreatedAt)
                VALUES ('admin', $passwordHash, 'Admin', 1, $createdAt)
                ON CONFLICT(Username) DO NOTHING;
                """;
            seed.Parameters.AddWithValue("$passwordHash", PasswordHasher.Hash(initialAdminPassword));
            seed.Parameters.AddWithValue("$createdAt", now);
            await seed.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async Task<bool> IsInitializedAsync(
        string connectionString,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT EXISTS (
                SELECT 1 FROM sqlite_master
                WHERE type = 'table' AND name = 'Users'
            );
            """;
        var usersTableExists = Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) == 1;
        if (!usersTableExists)
        {
            return false;
        }

        command.CommandText = "SELECT EXISTS (SELECT 1 FROM Users WHERE Username = 'admin' AND Role = 'Admin');";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
            CultureInfo.InvariantCulture) == 1;
    }

    public static async Task BackupDatabaseAsync(
        string connectionString,
        string destinationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationPath);

        var fullPath = Path.GetFullPath(destinationPath);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var destConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = fullPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        await using var source =
            await SqliteConnectionFactory.OpenAsync(connectionString, cancellationToken).ConfigureAwait(false);
        await using var destination = new SqliteConnection(destConnectionString);
        await destination.OpenAsync(cancellationToken).ConfigureAwait(false);
        source.BackupDatabase(destination);
    }

    private static async Task EnsureColumnExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        string columnName,
        string columnDefinition,
        CancellationToken cancellationToken)
    {
        var exists = false;
        await using (var pragma = connection.CreateCommand())
        {
            pragma.Transaction = transaction;
            pragma.CommandText = $"PRAGMA table_info({tableName});";
            await using var reader = await pragma.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                if (string.Equals(reader.GetString(1), columnName, StringComparison.OrdinalIgnoreCase))
                {
                    exists = true;
                    break;
                }
            }
        }

        if (!exists)
        {
            await using var alter = connection.CreateCommand();
            alter.Transaction = transaction;
            alter.CommandText = $"ALTER TABLE {tableName} ADD COLUMN {columnName} {columnDefinition};";
            await alter.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task SeedDefaultSettingsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string now,
        CancellationToken cancellationToken)
    {
        (string Key, string Value)[] defaults =
        [
            ("StoreName", "PharmacyPOS Clinic & Drugstore"),
            ("StoreAddress", ""),
            ("StoreTin", ""),
            ("StoreBranchCode", "00000"),
            ("StorePhone", ""),
            ("VatRegistered", "1"),
            ("VatRate", "0.12"),
            ("BirPosModeEnabled", "0"),
            ("BirMinNumber", ""),
            ("BirPtuNumber", ""),
            ("BirPtuDateIssued", ""),
            ("BirMachineSerial", ""),
            ("BirAccreditationNumber", ""),
            ("BirAccreditationDateIssued", ""),
            ("BirDeveloperName", ""),
            ("BirDeveloperAddress", ""),
            ("BirDeveloperTin", ""),
            ("BirLastInvoiceSequence", "0"),
            ("BirAccumulatingGrandTotal", "0.00"),
            ("BirResetCounter", "0"),
            ("PrinterTransport", "Disabled"),
            ("PrinterTarget", ""),
            ("PrinterTcpPort", "9100"),
            ("PrinterSerialBaud", "9600"),
            ("PrinterPaperWidthChars", "48"),
            ("OpenCashDrawerOnPrint", "0"),
            ("ServerPort", "5050"),
            ("ShortcutKeyMapJson", JsonSerializer.Serialize(PosShortcutDefaults.CreateDefault()))
        ];

        foreach (var (key, value) in defaults)
        {
            await using var insert = connection.CreateCommand();
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO AppSettings (Key, Value, UpdatedAt)
                VALUES ($key, $value, $updatedAt)
                ON CONFLICT(Key) DO NOTHING;
                """;
            insert.Parameters.AddWithValue("$key", key);
            insert.Parameters.AddWithValue("$value", value);
            insert.Parameters.AddWithValue("$updatedAt", now);
            await insert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}
