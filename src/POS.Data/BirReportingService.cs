using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class BirReportingService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<DailySalesSummary> GetDailySalesSummaryAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        return await ComputeSummaryAsync(connection, null, date, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OrderSummary>> GetStatutoryDiscountReportAsync(
        DateOnly fromDate,
        DateOnly toDate,
        DiscountType? filter = null,
        CancellationToken cancellationToken = default)
    {
        var from = fromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var to = toDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var results = new List<OrderSummary>();

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT o.Id, o.InvoiceNumber, o.ManualInvoiceNumber, o.BirInvoiceSequence, o.QueueNumber,
                   o.PatientName, o.DiscountType, o.SubtotalAmount, o.DiscountAmount, o.TotalAmount,
                   o.PaymentStatus, o.OrderStatus, o.CashierUserId, u.Username, o.ReprintCount, o.CreatedAt
            FROM Orders o
            JOIN Users u ON u.Id = o.CashierUserId
            WHERE substr(o.CreatedAt, 1, 10) BETWEEN $from AND $to
              AND o.DiscountType <> 'None'
              AND ($filter IS NULL OR o.DiscountType = $filter)
            ORDER BY o.Id ASC;
            """;
        cmd.Parameters.AddWithValue("$from", from);
        cmd.Parameters.AddWithValue("$to", to);
        cmd.Parameters.AddWithValue("$filter", filter.HasValue ? filter.Value.ToString() : DBNull.Value);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new OrderSummary(
                reader.GetInt64(0),
                reader.GetString(1),
                reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetInt64(3),
                reader.GetInt32(4),
                reader.GetString(5),
                Enum.TryParse<DiscountType>(reader.GetString(6), true, out var dt) ? dt : DiscountType.None,
                reader.GetDecimal(7),
                reader.GetDecimal(8),
                reader.GetDecimal(9),
                Enum.TryParse<PaymentStatus>(reader.GetString(10), true, out var ps) ? ps : PaymentStatus.Unpaid,
                Enum.Parse<OrderStatus>(reader.GetString(11), true),
                reader.GetInt64(12),
                reader.GetString(13),
                reader.GetInt32(14),
                reader.GetString(15)));
        }

        return results;
    }

    public async Task<ShiftReadingRecord> GenerateReadingAsync(
        ReadingType readingType,
        long userId,
        DateOnly? date = null,
        CancellationToken cancellationToken = default)
    {
        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O");
        var businessDate = date ?? DateOnly.FromDateTime(nowOffset.UtcDateTime);
        var businessDateStr = businessDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var settings = await SettingsService.LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var summary = await ComputeSummaryAsync(connection, transaction, businessDate, cancellationToken).ConfigureAwait(false);

        string beginningInvoice = "";
        string endingInvoice = "";
        await using (var invCmd = connection.CreateCommand())
        {
            invCmd.Transaction = transaction;
            invCmd.CommandText = """
                SELECT
                    (SELECT InvoiceNumber FROM Orders WHERE substr(CreatedAt, 1, 10) = $date ORDER BY Id ASC LIMIT 1),
                    (SELECT InvoiceNumber FROM Orders WHERE substr(CreatedAt, 1, 10) = $date ORDER BY Id DESC LIMIT 1);
                """;
            invCmd.Parameters.AddWithValue("$date", businessDateStr);
            await using var reader = await invCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                beginningInvoice = reader.IsDBNull(0) ? "NONE" : reader.GetString(0);
                endingInvoice = reader.IsDBNull(1) ? "NONE" : reader.GetString(1);
            }
        }

        decimal previousGrandTotal = 0m;
        await using (var prevCmd = connection.CreateCommand())
        {
            prevCmd.Transaction = transaction;
            prevCmd.CommandText = """
                SELECT NewGrandTotal
                FROM ShiftReadings
                WHERE ReadingType = 'ZReading'
                ORDER BY Id DESC
                LIMIT 1;
                """;
            var prevObj = await prevCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
            if (prevObj is not null && prevObj is not DBNull)
            {
                previousGrandTotal = Convert.ToDecimal(prevObj, CultureInfo.InvariantCulture);
            }
        }

        var newGrandTotal = settings.BirAccumulatingGrandTotal > 0m
            ? settings.BirAccumulatingGrandTotal
            : PosTaxCalculator.RoundMoney(previousGrandTotal + summary.NetSales);

        string username;
        await using (var uCmd = connection.CreateCommand())
        {
            uCmd.Transaction = transaction;
            uCmd.CommandText = "SELECT Username FROM Users WHERE Id = $id;";
            uCmd.Parameters.AddWithValue("$id", userId);
            username = (await uCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) as string) ?? "unknown";
        }

        var snapshot = BuildReadingText(
            readingType, settings, summary, businessDateStr,
            beginningInvoice, endingInvoice, previousGrandTotal, newGrandTotal,
            settings.BirResetCounter, username, now);

        long id;
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = """
                INSERT INTO ShiftReadings
                    (ReadingType, BusinessDate, TransactionCount, VoidCount,
                     GrossSales, DiscountTotal, NetSales,
                     VatableSales, VatExemptSales, ZeroRatedSales, VatAmount,
                     CashTotal, CardTotal, EWalletTotal,
                     BeginningInvoice, EndingInvoice,
                     PreviousGrandTotal, NewGrandTotal, ResetCounter,
                     RawTextSnapshot, UserId, CreatedAt)
                VALUES
                    ($type, $date, $txCount, $voidCount,
                     $gross, $disc, $net,
                     $vatable, $vatEx, $zero, $vat,
                     $cash, $card, $ewallet,
                     $beg, $end,
                     $prevGt, $newGt, $reset,
                     $raw, $userId, $createdAt);
                SELECT last_insert_rowid();
                """;
            insert.Parameters.AddWithValue("$type", readingType.ToString());
            insert.Parameters.AddWithValue("$date", businessDateStr);
            insert.Parameters.AddWithValue("$txCount", summary.CompletedCount);
            insert.Parameters.AddWithValue("$voidCount", summary.VoidCount);
            insert.Parameters.AddWithValue("$gross", summary.GrossSales);
            insert.Parameters.AddWithValue("$disc", summary.DiscountTotal);
            insert.Parameters.AddWithValue("$net", summary.NetSales);
            insert.Parameters.AddWithValue("$vatable", summary.VatableSales);
            insert.Parameters.AddWithValue("$vatEx", summary.VatExemptSales);
            insert.Parameters.AddWithValue("$zero", summary.ZeroRatedSales);
            insert.Parameters.AddWithValue("$vat", summary.VatAmount);
            insert.Parameters.AddWithValue("$cash", summary.CashTotal);
            insert.Parameters.AddWithValue("$card", summary.CardTotal);
            insert.Parameters.AddWithValue("$ewallet", summary.EWalletTotal);
            insert.Parameters.AddWithValue("$beg", beginningInvoice);
            insert.Parameters.AddWithValue("$end", endingInvoice);
            insert.Parameters.AddWithValue("$prevGt", previousGrandTotal);
            insert.Parameters.AddWithValue("$newGt", newGrandTotal);
            insert.Parameters.AddWithValue("$reset", settings.BirResetCounter);
            insert.Parameters.AddWithValue("$raw", snapshot);
            insert.Parameters.AddWithValue("$userId", userId);
            insert.Parameters.AddWithValue("$createdAt", now);
            id = Convert.ToInt64(
                await insert.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        await CheckoutService.InsertEJournalAsync(connection, transaction, businessDateStr,
            readingType.ToString().ToUpperInvariant(), $"{readingType}-{id}", snapshot, userId, now, cancellationToken)
            .ConfigureAwait(false);
        await AuthService.WriteAuditAsync(connection, transaction, userId, "BIR_READING",
            $"Generated {readingType} #{id} for {businessDateStr} (Net={summary.NetSales:F2}, GT={newGrandTotal:F2}).",
            now, cancellationToken).ConfigureAwait(false);

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);

        return new ShiftReadingRecord(
            id, readingType, businessDateStr, summary.CompletedCount, summary.VoidCount,
            summary.GrossSales, summary.DiscountTotal, summary.NetSales,
            summary.VatableSales, summary.VatExemptSales, summary.ZeroRatedSales, summary.VatAmount,
            summary.CashTotal, summary.CardTotal, summary.EWalletTotal,
            beginningInvoice, endingInvoice, previousGrandTotal, newGrandTotal,
            settings.BirResetCounter, snapshot, userId, username, now);
    }

    public async Task<string> ExportDailyEJournalTextAsync(
        DateOnly date,
        CancellationToken cancellationToken = default)
    {
        var businessDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var sb = new StringBuilder();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        var settings = await SettingsService.LoadAsync(connection, null, cancellationToken).ConfigureAwait(false);

        sb.AppendLine("================================================");
        sb.AppendLine(CultureInfo.InvariantCulture, $"PHARMACYPOS ELECTRONIC JOURNAL ({businessDate})");
        sb.AppendLine(CultureInfo.InvariantCulture, $"STORE: {settings.StoreName}");
        if (!string.IsNullOrWhiteSpace(settings.StoreTin))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"TIN: {settings.StoreTin}-{settings.StoreBranchCode}");
        }
        if (!string.IsNullOrWhiteSpace(settings.BirMinNumber))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"MIN: {settings.BirMinNumber}");
        }
        sb.AppendLine("================================================");

        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT Id, EntryType, ReferenceNumber, ContentText, CreatedAt
            FROM EJournalEntries
            WHERE BusinessDate = $date
            ORDER BY Id ASC;
            """;
        cmd.Parameters.AddWithValue("$date", businessDate);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        var count = 0;
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            count++;
            sb.AppendLine(CultureInfo.InvariantCulture,
                $"--- ENTRY #{reader.GetInt64(0)} [{reader.GetString(1)}] REF={reader.GetString(2)} AT={reader.GetString(4)} ---");
            sb.AppendLine(reader.GetString(3));
            sb.AppendLine();
        }

        if (count == 0)
        {
            sb.AppendLine("(No electronic journal entries recorded for this date.)");
        }

        return sb.ToString();
    }

    public async Task<string> WriteDailyEJournalFileAsync(
        DateOnly date,
        string directory,
        CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(directory);
        var fileName = $"ejournal-{date:yyyy-MM-dd}.txt";
        var fullPath = Path.Combine(directory, fileName);
        var content = await ExportDailyEJournalTextAsync(date, cancellationToken).ConfigureAwait(false);
        await File.WriteAllTextAsync(fullPath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
        return fullPath;
    }

    public async Task<IReadOnlyList<AuditLogRecord>> ListAuditLogsAsync(
        int limit = 150,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var results = new List<AuditLogRecord>();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT a.Id, a.UserId, u.Username, a.Action, a.Details, a.CreatedAt
            FROM AuditLog a
            JOIN Users u ON u.Id = a.UserId
            ORDER BY a.Id DESC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$limit", safeLimit);
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new AuditLogRecord(
                reader.GetInt64(0),
                reader.GetInt64(1),
                reader.GetString(2),
                reader.GetString(3),
                reader.GetString(4),
                reader.GetString(5)));
        }

        return results;
    }

    private static async Task<DailySalesSummary> ComputeSummaryAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        DateOnly date,
        CancellationToken cancellationToken)
    {
        var businessDate = date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var settings = await SettingsService.LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        int completedCount = 0, voidCount = 0;
        decimal gross = 0m, disc = 0m, net = 0m, vatable = 0m, vatEx = 0m, zero = 0m, vat = 0m;
        decimal cash = 0m, card = 0m, ewallet = 0m;

        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT
                    SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN 1 ELSE 0 END),
                    SUM(CASE WHEN o.OrderStatus = 'Voided' THEN 1 ELSE 0 END),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.SubtotalAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.DiscountAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.TotalAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.VatableSales ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.VatExemptSales ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.ZeroRatedSales ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' THEN o.VatAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' AND p.PaymentMethod = 'Cash' THEN o.TotalAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' AND p.PaymentMethod = 'Card' THEN o.TotalAmount ELSE 0 END), 0),
                    COALESCE(SUM(CASE WHEN o.OrderStatus <> 'Voided' AND o.PaymentStatus = 'Paid' AND p.PaymentMethod = 'EWallet' THEN o.TotalAmount ELSE 0 END), 0)
                FROM Orders o
                LEFT JOIN Payments p ON p.Id = (
                    SELECT MAX(p2.Id) FROM Payments p2 WHERE p2.OrderId = o.Id
                )
                WHERE substr(o.CreatedAt, 1, 10) = $date;
                """;
            cmd.Parameters.AddWithValue("$date", businessDate);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                completedCount = reader.IsDBNull(0) ? 0 : reader.GetInt32(0);
                voidCount = reader.IsDBNull(1) ? 0 : reader.GetInt32(1);
                gross = reader.GetDecimal(2);
                disc = reader.GetDecimal(3);
                net = reader.GetDecimal(4);
                vatable = reader.GetDecimal(5);
                vatEx = reader.GetDecimal(6);
                zero = reader.GetDecimal(7);
                vat = reader.GetDecimal(8);
                cash = reader.GetDecimal(9);
                card = reader.GetDecimal(10);
                ewallet = reader.GetDecimal(11);
            }
        }

        return new DailySalesSummary(
            businessDate, completedCount, voidCount,
            PosTaxCalculator.RoundMoney(gross),
            PosTaxCalculator.RoundMoney(disc),
            PosTaxCalculator.RoundMoney(net),
            PosTaxCalculator.RoundMoney(vatable),
            PosTaxCalculator.RoundMoney(vatEx),
            PosTaxCalculator.RoundMoney(zero),
            PosTaxCalculator.RoundMoney(vat),
            PosTaxCalculator.RoundMoney(cash),
            PosTaxCalculator.RoundMoney(card),
            PosTaxCalculator.RoundMoney(ewallet),
            settings.BirLastInvoiceSequence,
            settings.BirAccumulatingGrandTotal);
    }

    private static string BuildReadingText(
        ReadingType type,
        AppConfigSettings settings,
        DailySalesSummary summary,
        string businessDate,
        string beginningInvoice,
        string endingInvoice,
        decimal previousGrandTotal,
        decimal newGrandTotal,
        int resetCounter,
        string username,
        string createdAt)
    {
        var sb = new StringBuilder();
        sb.AppendLine(settings.StoreName);
        if (!string.IsNullOrWhiteSpace(settings.StoreTin))
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"TIN: {settings.StoreTin}-{settings.StoreBranchCode}");
        }
        sb.AppendLine("--------------------------------");
        sb.AppendLine(type == ReadingType.XReading ? "*** X-READING (SHIFT) ***" : "*** Z-READING (END OF DAY) ***");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Business Date : {businessDate}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Generated At  : {createdAt}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Generated By  : {username}");
        sb.AppendLine("--------------------------------");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Beg. Invoice  : {beginningInvoice}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"End. Invoice  : {endingInvoice}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Transactions  : {summary.CompletedCount}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Voided Count  : {summary.VoidCount}");
        sb.AppendLine("--------------------------------");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Gross Sales   : {summary.GrossSales:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Discounts     : {summary.DiscountTotal:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NET SALES     : {summary.NetSales:N2}");
        sb.AppendLine("--------------------------------");
        sb.AppendLine(CultureInfo.InvariantCulture, $"VATable Sales : {summary.VatableSales:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"VAT-Exempt    : {summary.VatExemptSales:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Zero-Rated    : {summary.ZeroRatedSales:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"VAT Amount    : {summary.VatAmount:N2}");
        sb.AppendLine("--------------------------------");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Cash          : {summary.CashTotal:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Card          : {summary.CardTotal:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"E-Wallet      : {summary.EWalletTotal:N2}");
        sb.AppendLine("--------------------------------");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Prev. GT      : {previousGrandTotal:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"NEW GRAND TOT : {newGrandTotal:N2}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Reset Counter : {resetCounter}");
        return sb.ToString();
    }
}
