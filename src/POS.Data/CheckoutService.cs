using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class CheckoutService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<TaxComputationResult> PreviewTaxAsync(
        CheckoutRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items.Count == 0)
        {
            return new TaxComputationResult(0, 0, 0, 0, 0, 0, 0);
        }

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        var settings = await SettingsService.LoadAsync(connection, null, cancellationToken).ConfigureAwait(false);
        var resolved = await ResolveItemsAsync(connection, null, request.Items, cancellationToken).ConfigureAwait(false);
        var taxInputs = resolved.Select(r => new TaxLineInput(r.MedicineId, r.UnitPrice, r.QuantityInBaseUnits, r.IsVatExempt)).ToList();
        return PosTaxCalculator.Calculate(taxInputs, settings.VatRegistered, settings.VatRate, request.DiscountType, request.PromoDiscountAmount);
    }

    public async Task<OrderDetail> CreateOrderAsync(
        CheckoutRequest request,
        long cashierUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.Items.Count == 0)
        {
            throw new ArgumentException("At least one item is required to complete a sale.", nameof(request));
        }

        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O");
        var businessDate = nowOffset.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var todayDateOnly = DateOnly.FromDateTime(nowOffset.UtcDateTime);

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var settings = await SettingsService.LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var resolvedItems = await ResolveItemsAsync(connection, transaction, request.Items, cancellationToken).ConfigureAwait(false);
        var taxInputs = resolvedItems.Select(r => new TaxLineInput(r.MedicineId, r.UnitPrice, r.QuantityInBaseUnits, r.IsVatExempt)).ToList();
        var tax = PosTaxCalculator.Calculate(taxInputs, settings.VatRegistered, settings.VatRate, request.DiscountType, request.PromoDiscountAmount);

        var amountTendered = 0m;
        var changeGiven = 0m;
        var paymentStatus = request.PayImmediately ? PaymentStatus.Paid : PaymentStatus.Unpaid;
        if (request.PayImmediately)
        {
            amountTendered = request.PaymentMethod == PaymentMethod.Cash
                ? PosTaxCalculator.RoundMoney(request.AmountTendered)
                : tax.NetTotal;
            if (request.PaymentMethod == PaymentMethod.Cash && amountTendered < tax.NetTotal)
            {
                throw new InvalidOperationException(
                    $"Insufficient payment tendered ({amountTendered:F2}) for total amount ({tax.NetTotal:F2}).");
            }

            changeGiven = PosTaxCalculator.RoundMoney(Math.Max(0m, amountTendered - tax.NetTotal));
        }

        // Daily queue number
        int queueNumber;
        await using (var qCmd = connection.CreateCommand())
        {
            qCmd.Transaction = transaction;
            qCmd.CommandText = """
                SELECT COALESCE(MAX(QueueNumber), 0) + 1
                FROM Orders
                WHERE substr(CreatedAt, 1, 10) = $today;
                """;
            qCmd.Parameters.AddWithValue("$today", businessDate);
            queueNumber = Convert.ToInt32(await qCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
        }

        string invoiceNumber;
        long? birSequence = null;
        if (request.PayImmediately && settings.BirPosModeEnabled)
        {
            var nextSeq = checked(settings.BirLastInvoiceSequence + 1);
            birSequence = nextSeq;
            invoiceNumber = $"SI-{nextSeq:D8}";
            var newGrandTotal = PosTaxCalculator.RoundMoney(settings.BirAccumulatingGrandTotal + tax.NetTotal);
            await SettingsService.SetValueAsync(connection, transaction, "BirLastInvoiceSequence",
                nextSeq.ToString(CultureInfo.InvariantCulture), now, cancellationToken).ConfigureAwait(false);
            await SettingsService.SetValueAsync(connection, transaction, "BirAccumulatingGrandTotal",
                newGrandTotal.ToString("0.00", CultureInfo.InvariantCulture), now, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var compactDate = nowOffset.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            invoiceNumber = $"ORD-{compactDate}-{queueNumber:D4}-{Random.Shared.Next(100, 999)}";
        }

        long orderId;
        await using (var insertOrder = connection.CreateCommand())
        {
            insertOrder.Transaction = transaction;
            insertOrder.CommandText = """
                INSERT INTO Orders
                    (InvoiceNumber, ManualInvoiceNumber, BirInvoiceSequence, QueueNumber,
                     PatientName, DoctorName, DoctorLicense,
                     DiscountType, DiscountIdNumber, DiscountHolderName,
                     SubtotalAmount, DiscountAmount, VatableSales, VatExemptSales, ZeroRatedSales, VatAmount, TotalAmount,
                     PaymentStatus, OrderStatus, CashierUserId, BuyerName, BuyerAddress, BuyerTin,
                     ReprintCount, VoidReason, CreatedAt)
                VALUES
                    ($inv, $manualInv, $birSeq, $queue,
                     $patient, $doctor, $license,
                     $discType, $discId, $discName,
                     $sub, $disc, $vatable, $vatExempt, $zeroRated, $vat, $total,
                     $payStatus, 'Pending', $cashier, $buyerName, $buyerAddr, $buyerTin,
                     0, '', $createdAt);
                SELECT last_insert_rowid();
                """;
            insertOrder.Parameters.AddWithValue("$inv", invoiceNumber);
            insertOrder.Parameters.AddWithValue("$manualInv", request.ManualInvoiceNumber.Trim());
            insertOrder.Parameters.AddWithValue("$birSeq", birSequence.HasValue ? birSequence.Value : DBNull.Value);
            insertOrder.Parameters.AddWithValue("$queue", queueNumber);
            insertOrder.Parameters.AddWithValue("$patient", request.PatientName.Trim());
            insertOrder.Parameters.AddWithValue("$doctor", request.DoctorName.Trim());
            insertOrder.Parameters.AddWithValue("$license", request.DoctorLicense.Trim());
            insertOrder.Parameters.AddWithValue("$discType", request.DiscountType.ToString());
            insertOrder.Parameters.AddWithValue("$discId", request.DiscountIdNumber.Trim());
            insertOrder.Parameters.AddWithValue("$discName", request.DiscountHolderName.Trim());
            insertOrder.Parameters.AddWithValue("$sub", tax.GrossSubtotal);
            insertOrder.Parameters.AddWithValue("$disc", tax.DiscountAmount);
            insertOrder.Parameters.AddWithValue("$vatable", tax.VatableSales);
            insertOrder.Parameters.AddWithValue("$vatExempt", tax.VatExemptSales);
            insertOrder.Parameters.AddWithValue("$zeroRated", tax.ZeroRatedSales);
            insertOrder.Parameters.AddWithValue("$vat", tax.VatAmount);
            insertOrder.Parameters.AddWithValue("$total", tax.NetTotal);
            insertOrder.Parameters.AddWithValue("$payStatus", paymentStatus.ToString());
            insertOrder.Parameters.AddWithValue("$cashier", cashierUserId);
            insertOrder.Parameters.AddWithValue("$buyerName", request.BuyerName.Trim());
            insertOrder.Parameters.AddWithValue("$buyerAddr", request.BuyerAddress.Trim());
            insertOrder.Parameters.AddWithValue("$buyerTin", request.BuyerTin.Trim());
            insertOrder.Parameters.AddWithValue("$createdAt", now);
            orderId = Convert.ToInt64(
                await insertOrder.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                CultureInfo.InvariantCulture);
        }

        // Allocate FEFO batches, deduct stock, insert OrderItems and StockMovements
        var journalLines = new StringBuilder();
        var journalHeader = request.PayImmediately ? "SALE" : "QUEUE_ORDER";
        journalLines.AppendLine(CultureInfo.InvariantCulture, $"{journalHeader} {invoiceNumber} | Q#{queueNumber} | {now}");
        if (!string.IsNullOrWhiteSpace(request.ManualInvoiceNumber))
        {
            journalLines.AppendLine(CultureInfo.InvariantCulture, $"MANUAL INVOICE #: {request.ManualInvoiceNumber.Trim()}");
        }

        foreach (var item in resolvedItems)
        {
            var allocations = await FefoAllocator.AllocateAsync(
                connection, transaction, item.MedicineId, item.QuantityInBaseUnits, todayDateOnly, cancellationToken)
                .ConfigureAwait(false);

            foreach (var alloc in allocations)
            {
                int balanceAfter;
                await using (var updateBatch = connection.CreateCommand())
                {
                    updateBatch.Transaction = transaction;
                    updateBatch.CommandText = """
                        UPDATE MedicineBatches
                        SET QuantityRemaining = QuantityRemaining - $qty,
                            Status = CASE WHEN QuantityRemaining - $qty = 0 THEN 'Depleted' ELSE Status END
                        WHERE Id = $batchId AND Status = 'Active' AND QuantityRemaining >= $qty AND ExpiryDate > $today;
                        """;
                    updateBatch.Parameters.AddWithValue("$qty", alloc.Quantity);
                    updateBatch.Parameters.AddWithValue("$batchId", alloc.BatchId);
                    updateBatch.Parameters.AddWithValue("$today", businessDate);
                    var rows = await updateBatch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                    if (rows != 1)
                    {
                        throw new InvalidOperationException($"Batch {alloc.BatchId} changed during checkout.");
                    }
                }

                await using (var balCmd = connection.CreateCommand())
                {
                    balCmd.Transaction = transaction;
                    balCmd.CommandText = "SELECT QuantityRemaining FROM MedicineBatches WHERE Id = $batchId;";
                    balCmd.Parameters.AddWithValue("$batchId", alloc.BatchId);
                    balanceAfter = Convert.ToInt32(
                        await balCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false),
                        CultureInfo.InvariantCulture);
                }

                var lineSubtotal = PosTaxCalculator.RoundMoney(alloc.Quantity * item.UnitPrice);
                await using (var insertItem = connection.CreateCommand())
                {
                    insertItem.Transaction = transaction;
                    insertItem.CommandText = """
                        INSERT INTO OrderItems (OrderId, MedicineId, BatchId, QuantityInBaseUnits, UnitPrice, Subtotal)
                        VALUES ($orderId, $medId, $batchId, $qty, $price, $sub);
                        """;
                    insertItem.Parameters.AddWithValue("$orderId", orderId);
                    insertItem.Parameters.AddWithValue("$medId", item.MedicineId);
                    insertItem.Parameters.AddWithValue("$batchId", alloc.BatchId);
                    insertItem.Parameters.AddWithValue("$qty", alloc.Quantity);
                    insertItem.Parameters.AddWithValue("$price", item.UnitPrice);
                    insertItem.Parameters.AddWithValue("$sub", lineSubtotal);
                    await insertItem.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                await using (var moveCmd = connection.CreateCommand())
                {
                    moveCmd.Transaction = transaction;
                    moveCmd.CommandText = """
                        INSERT INTO StockMovements
                            (MedicineId, BatchId, MovementType, QuantityDelta, BalanceAfter,
                             ReferenceNumber, ReasonNote, UserId, CreatedAt)
                        VALUES
                            ($medId, $batchId, 'SALE_DISPENSE', $delta, $balance,
                             $ref, 'FEFO POS checkout dispense.', $userId, $createdAt);
                        """;
                    moveCmd.Parameters.AddWithValue("$medId", item.MedicineId);
                    moveCmd.Parameters.AddWithValue("$batchId", alloc.BatchId);
                    moveCmd.Parameters.AddWithValue("$delta", -alloc.Quantity);
                    moveCmd.Parameters.AddWithValue("$balance", balanceAfter);
                    moveCmd.Parameters.AddWithValue("$ref", invoiceNumber);
                    moveCmd.Parameters.AddWithValue("$userId", cashierUserId);
                    moveCmd.Parameters.AddWithValue("$createdAt", now);
                    await moveCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }

                journalLines.AppendLine(CultureInfo.InvariantCulture,
                    $"  - {item.DisplayName} x{alloc.Quantity} @ {item.UnitPrice:F2} = {lineSubtotal:F2} (Batch #{alloc.BatchId})");
            }
        }

        if (request.PayImmediately)
        {
            await using var paymentCmd = connection.CreateCommand();
            paymentCmd.Transaction = transaction;
            paymentCmd.CommandText = """
                INSERT INTO Payments (OrderId, PaymentMethod, AmountTendered, ChangeGiven, PaidAt)
                VALUES ($orderId, $method, $tendered, $change, $paidAt);
                """;
            paymentCmd.Parameters.AddWithValue("$orderId", orderId);
            paymentCmd.Parameters.AddWithValue("$method", request.PaymentMethod.ToString());
            paymentCmd.Parameters.AddWithValue("$tendered", amountTendered);
            paymentCmd.Parameters.AddWithValue("$change", changeGiven);
            paymentCmd.Parameters.AddWithValue("$paidAt", now);
            await paymentCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        journalLines.AppendLine(CultureInfo.InvariantCulture,
            $"SUB={tax.GrossSubtotal:F2} DISC({request.DiscountType})={tax.DiscountAmount:F2} NET={tax.NetTotal:F2} VATABLE={tax.VatableSales:F2} VATEX={tax.VatExemptSales:F2} VAT={tax.VatAmount:F2}");
        if (request.PayImmediately)
        {
            journalLines.AppendLine(CultureInfo.InvariantCulture,
                $"PAY={request.PaymentMethod} TENDERED={amountTendered:F2} CHANGE={changeGiven:F2}");
        }
        else
        {
            journalLines.AppendLine("PAY=UNPAID (SENT TO ADMIN QUEUE)");
        }

        await InsertEJournalAsync(connection, transaction, businessDate,
            request.PayImmediately ? "SALE" : "QUEUE_ORDER", invoiceNumber,
            journalLines.ToString(), cashierUserId, now, cancellationToken).ConfigureAwait(false);

        await AuthService.WriteAuditAsync(connection, transaction, cashierUserId,
            request.PayImmediately ? "ORDER_CREATE" : "ORDER_QUEUE",
            request.PayImmediately
                ? $"Created & paid {invoiceNumber} (Q#{queueNumber}, Total={tax.NetTotal:F2}, Discount={request.DiscountType})."
                : $"Sent order {invoiceNumber} to Admin queue (Q#{queueNumber}, Total={tax.NetTotal:F2}, Discount={request.DiscountType}, Unpaid).",
            now, cancellationToken).ConfigureAwait(false);

        var detail = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Failed to reload created order.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return detail;
    }

    public async Task<OrderDetail> TenderOrderAsync(
        long orderId,
        TenderOrderRequest request,
        long adminUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O");
        var businessDate = nowOffset.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var settings = await SettingsService.LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        var order = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Order {orderId} was not found.");

        if (order.OrderStatus == OrderStatus.Voided)
        {
            throw new InvalidOperationException($"Cannot tender payment for voided order {order.InvoiceNumber}.");
        }

        var amountTendered = request.PaymentMethod == PaymentMethod.Cash
            ? PosTaxCalculator.RoundMoney(request.AmountTendered)
            : order.TotalAmount;
        if (request.PaymentMethod == PaymentMethod.Cash && amountTendered < order.TotalAmount)
        {
            throw new InvalidOperationException(
                $"Insufficient payment tendered ({amountTendered:F2}) for total amount ({order.TotalAmount:F2}).");
        }

        var changeGiven = PosTaxCalculator.RoundMoney(Math.Max(0m, amountTendered - order.TotalAmount));
        var isChangeOfBills = order.PaymentStatus == PaymentStatus.Paid;

        // Append-only immutable payment row (preserves BIR TR_Payments_NoUpdate/NoDelete triggers)
        await using (var paymentCmd = connection.CreateCommand())
        {
            paymentCmd.Transaction = transaction;
            paymentCmd.CommandText = """
                INSERT INTO Payments (OrderId, PaymentMethod, AmountTendered, ChangeGiven, PaidAt)
                VALUES ($orderId, $method, $tendered, $change, $paidAt);
                """;
            paymentCmd.Parameters.AddWithValue("$orderId", orderId);
            paymentCmd.Parameters.AddWithValue("$method", request.PaymentMethod.ToString());
            paymentCmd.Parameters.AddWithValue("$tendered", amountTendered);
            paymentCmd.Parameters.AddWithValue("$change", changeGiven);
            paymentCmd.Parameters.AddWithValue("$paidAt", now);
            await paymentCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var newInvoiceNumber = order.InvoiceNumber;
        var newBirSeq = order.BirInvoiceSequence;
        if (!isChangeOfBills && settings.BirPosModeEnabled && order.BirInvoiceSequence is null)
        {
            var nextSeq = checked(settings.BirLastInvoiceSequence + 1);
            newBirSeq = nextSeq;
            newInvoiceNumber = $"SI-{nextSeq:D8}";
            var newGrandTotal = PosTaxCalculator.RoundMoney(settings.BirAccumulatingGrandTotal + order.TotalAmount);
            await SettingsService.SetValueAsync(connection, transaction, "BirLastInvoiceSequence",
                nextSeq.ToString(CultureInfo.InvariantCulture), now, cancellationToken).ConfigureAwait(false);
            await SettingsService.SetValueAsync(connection, transaction, "BirAccumulatingGrandTotal",
                newGrandTotal.ToString("0.00", CultureInfo.InvariantCulture), now, cancellationToken).ConfigureAwait(false);
        }

        var manualInvoice = string.IsNullOrWhiteSpace(request.ManualInvoiceNumber)
            ? order.ManualInvoiceNumber
            : request.ManualInvoiceNumber.Trim();

        var newStatus = request.CompleteImmediately
            ? OrderStatus.Completed
            : order.OrderStatus == OrderStatus.Completed
                ? OrderStatus.Completed
                : OrderStatus.ReadyForPickup;

        await using (var updateOrder = connection.CreateCommand())
        {
            updateOrder.Transaction = transaction;
            updateOrder.CommandText = """
                UPDATE Orders
                SET InvoiceNumber = $inv,
                    BirInvoiceSequence = $birSeq,
                    ManualInvoiceNumber = $manualInv,
                    PaymentStatus = 'Paid',
                    OrderStatus = $status
                WHERE Id = $id;
                """;
            updateOrder.Parameters.AddWithValue("$inv", newInvoiceNumber);
            updateOrder.Parameters.AddWithValue("$birSeq", newBirSeq.HasValue ? newBirSeq.Value : DBNull.Value);
            updateOrder.Parameters.AddWithValue("$manualInv", manualInvoice);
            updateOrder.Parameters.AddWithValue("$status", newStatus.ToString());
            updateOrder.Parameters.AddWithValue("$id", orderId);
            await updateOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        var journalType = isChangeOfBills ? "CHANGE_BILLS" : "SALE_TENDER";
        var auditAction = isChangeOfBills ? "ORDER_CHANGE_BILLS" : "ORDER_TENDER";
        var detailMsg = isChangeOfBills
            ? $"Change of bills for {newInvoiceNumber} (Q#{order.QueueNumber}): {order.PaymentMethod} {order.AmountTendered:F2} (chg {order.ChangeGiven:F2}) -> {request.PaymentMethod} {amountTendered:F2} (chg {changeGiven:F2}). Status={newStatus}."
            : $"Accepted payment for {newInvoiceNumber} (Q#{order.QueueNumber}): {request.PaymentMethod} {amountTendered:F2}, Total={order.TotalAmount:F2}, Change={changeGiven:F2}, ManualSI='{manualInvoice}', Status={newStatus}.";

        await InsertEJournalAsync(connection, transaction, businessDate, journalType, newInvoiceNumber,
            detailMsg, adminUserId, now, cancellationToken).ConfigureAwait(false);
        await AuthService.WriteAuditAsync(connection, transaction, adminUserId, auditAction,
            detailMsg, now, cancellationToken).ConfigureAwait(false);

        var updated = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Failed to reload tendered order.");
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<OrderDetail> VoidOrderAsync(
        long orderId,
        string reason,
        long approvingUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O");
        var businessDate = nowOffset.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var order = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Order {orderId} was not found.");

        if (order.OrderStatus == OrderStatus.Voided)
        {
            throw new InvalidOperationException($"Order {order.InvoiceNumber} is already voided.");
        }

        await using (var updateOrder = connection.CreateCommand())
        {
            updateOrder.Transaction = transaction;
            updateOrder.CommandText = """
                UPDATE Orders
                SET OrderStatus = 'Voided',
                    VoidReason = $reason,
                    VoidedByUserId = $userId,
                    VoidedAt = $voidedAt
                WHERE Id = $id;
                """;
            updateOrder.Parameters.AddWithValue("$reason", reason.Trim());
            updateOrder.Parameters.AddWithValue("$userId", approvingUserId);
            updateOrder.Parameters.AddWithValue("$voidedAt", now);
            updateOrder.Parameters.AddWithValue("$id", orderId);
            await updateOrder.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        foreach (var line in order.Items)
        {
            string batchStatus;
            string expiryDate;
            int qtyRemaining;
            await using (var getBatch = connection.CreateCommand())
            {
                getBatch.Transaction = transaction;
                getBatch.CommandText = "SELECT QuantityRemaining, Status, ExpiryDate FROM MedicineBatches WHERE Id = $id;";
                getBatch.Parameters.AddWithValue("$id", line.BatchId);
                await using var reader = await getBatch.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    throw new InvalidOperationException($"Batch {line.BatchId} missing during void.");
                }

                qtyRemaining = reader.GetInt32(0);
                batchStatus = reader.GetString(1);
                expiryDate = reader.GetString(2);
            }

            var newQty = checked(qtyRemaining + line.QuantityInBaseUnits);
            var expiry = DateOnly.ParseExact(expiryDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var newStatus = batchStatus == nameof(BatchStatus.Depleted) && expiry > DateOnly.FromDateTime(nowOffset.UtcDateTime)
                ? nameof(BatchStatus.Active)
                : batchStatus;

            await using (var restoreBatch = connection.CreateCommand())
            {
                restoreBatch.Transaction = transaction;
                restoreBatch.CommandText = """
                    UPDATE MedicineBatches
                    SET QuantityRemaining = $qty, Status = $status
                    WHERE Id = $id;
                    """;
                restoreBatch.Parameters.AddWithValue("$qty", newQty);
                restoreBatch.Parameters.AddWithValue("$status", newStatus);
                restoreBatch.Parameters.AddWithValue("$id", line.BatchId);
                await restoreBatch.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }

            await using (var moveCmd = connection.CreateCommand())
            {
                moveCmd.Transaction = transaction;
                moveCmd.CommandText = """
                    INSERT INTO StockMovements
                        (MedicineId, BatchId, MovementType, QuantityDelta, BalanceAfter,
                         ReferenceNumber, ReasonNote, UserId, CreatedAt)
                    VALUES
                        ($medId, $batchId, 'SALE_VOID', $delta, $balance,
                         $ref, $reason, $userId, $createdAt);
                    """;
                moveCmd.Parameters.AddWithValue("$medId", line.MedicineId);
                moveCmd.Parameters.AddWithValue("$batchId", line.BatchId);
                moveCmd.Parameters.AddWithValue("$delta", line.QuantityInBaseUnits);
                moveCmd.Parameters.AddWithValue("$balance", newQty);
                moveCmd.Parameters.AddWithValue("$ref", order.InvoiceNumber);
                moveCmd.Parameters.AddWithValue("$reason", $"Voided sale: {reason.Trim()}");
                moveCmd.Parameters.AddWithValue("$userId", approvingUserId);
                moveCmd.Parameters.AddWithValue("$createdAt", now);
                await moveCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        await InsertEJournalAsync(connection, transaction, businessDate, "VOID", order.InvoiceNumber,
            $"VOID {order.InvoiceNumber} | Amount={order.TotalAmount:F2} | Reason={reason.Trim()} | {now}",
            approvingUserId, now, cancellationToken).ConfigureAwait(false);

        await AuthService.WriteAuditAsync(connection, transaction, approvingUserId, "ORDER_VOID",
            $"Voided {order.InvoiceNumber} (Total={order.TotalAmount:F2}). Reason: {reason.Trim()}",
            now, cancellationToken).ConfigureAwait(false);

        var updated = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated!;
    }

    public async Task<OrderDetail> UpdateQueueStatusAsync(
        long orderId,
        OrderStatus newStatus,
        long userId,
        CancellationToken cancellationToken = default)
    {
        if (newStatus == OrderStatus.Voided)
        {
            throw new InvalidOperationException("Use VoidOrderAsync to void an order.");
        }

        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var current = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"Order {orderId} was not found.");
        if (current.OrderStatus == OrderStatus.Voided)
        {
            throw new InvalidOperationException("Cannot change queue status of a voided order.");
        }

        if (newStatus == OrderStatus.Completed && current.PaymentStatus != PaymentStatus.Paid)
        {
            throw new InvalidOperationException("Order must be accepted and paid before marking Completed.");
        }

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Orders SET OrderStatus = $status WHERE Id = $id;";
            update.Parameters.AddWithValue("$status", newStatus.ToString());
            update.Parameters.AddWithValue("$id", orderId);
            await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await AuthService.WriteAuditAsync(connection, transaction, userId, "QUEUE_STATUS",
            $"Order {current.InvoiceNumber} (Q#{current.QueueNumber}) status {current.OrderStatus} -> {newStatus}.",
            now, cancellationToken).ConfigureAwait(false);

        var updated = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)!;
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated!;
    }

    public async Task<OrderDetail> RecordReprintAsync(
        long orderId,
        long userId,
        CancellationToken cancellationToken = default)
    {
        var nowOffset = DateTimeOffset.UtcNow;
        var now = nowOffset.ToString("O");
        var businessDate = nowOffset.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        await using (var update = connection.CreateCommand())
        {
            update.Transaction = transaction;
            update.CommandText = "UPDATE Orders SET ReprintCount = ReprintCount + 1 WHERE Id = $id;";
            update.Parameters.AddWithValue("$id", orderId);
            var rows = await update.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (rows != 1)
            {
                throw new KeyNotFoundException($"Order {orderId} was not found.");
            }
        }

        var updated = await LoadOrderDetailAsync(connection, transaction, orderId, cancellationToken).ConfigureAwait(false)!;
        await InsertEJournalAsync(connection, transaction, businessDate, "REPRINT", updated!.InvoiceNumber,
            $"REPRINT #{updated.ReprintCount} of {updated.InvoiceNumber} | {now}",
            userId, now, cancellationToken).ConfigureAwait(false);
        await AuthService.WriteAuditAsync(connection, transaction, userId, "INVOICE_REPRINT",
            $"Reprinted {updated.InvoiceNumber} (ReprintCount={updated.ReprintCount}).",
            now, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    public async Task<OrderDetail?> GetOrderDetailAsync(long orderId, CancellationToken cancellationToken = default)
    {
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        return await LoadOrderDetailAsync(connection, null, orderId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<OrderSummary>> ListOrdersAsync(
        DateOnly? date = null,
        OrderStatus? status = null,
        int limit = 100,
        CancellationToken cancellationToken = default)
    {
        var safeLimit = Math.Clamp(limit, 1, 500);
        var datePrefix = date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var statusStr = status?.ToString();
        var results = new List<OrderSummary>();

        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT o.Id, o.InvoiceNumber, o.ManualInvoiceNumber, o.BirInvoiceSequence, o.QueueNumber,
                   o.PatientName, o.DiscountType, o.SubtotalAmount, o.DiscountAmount, o.TotalAmount,
                   o.PaymentStatus, o.OrderStatus, o.CashierUserId, u.Username, o.ReprintCount, o.CreatedAt
            FROM Orders o
            JOIN Users u ON u.Id = o.CashierUserId
            WHERE ($datePrefix IS NULL OR substr(o.CreatedAt, 1, 10) = $datePrefix)
              AND ($status IS NULL OR o.OrderStatus = $status)
            ORDER BY o.Id DESC
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$datePrefix", (object?)datePrefix ?? DBNull.Value);
        command.Parameters.AddWithValue("$status", (object?)statusStr ?? DBNull.Value);
        command.Parameters.AddWithValue("$limit", safeLimit);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new OrderSummary(
                Id: reader.GetInt64(0),
                InvoiceNumber: reader.GetString(1),
                ManualInvoiceNumber: reader.GetString(2),
                BirInvoiceSequence: reader.IsDBNull(3) ? null : reader.GetInt64(3),
                QueueNumber: reader.GetInt32(4),
                PatientName: reader.GetString(5),
                DiscountType: Enum.TryParse<DiscountType>(reader.GetString(6), true, out var d) ? d : DiscountType.None,
                SubtotalAmount: reader.GetDecimal(7),
                DiscountAmount: reader.GetDecimal(8),
                TotalAmount: reader.GetDecimal(9),
                PaymentStatus: Enum.TryParse<PaymentStatus>(reader.GetString(10), true, out var ps) ? ps : PaymentStatus.Unpaid,
                OrderStatus: Enum.Parse<OrderStatus>(reader.GetString(11), true),
                CashierUserId: reader.GetInt64(12),
                CashierUsername: reader.GetString(13),
                ReprintCount: reader.GetInt32(14),
                CreatedAt: reader.GetString(15)));
        }

        return results;
    }

    public async Task<IReadOnlyList<QueueBoardItem>> GetPublicQueueBoardAsync(
        CancellationToken cancellationToken = default)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var results = new List<QueueBoardItem>();
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT Id, QueueNumber, OrderStatus, CreatedAt
            FROM Orders
            WHERE substr(CreatedAt, 1, 10) = $today
              AND OrderStatus IN ('Pending', 'ReadyForPickup')
            ORDER BY CASE OrderStatus WHEN 'ReadyForPickup' THEN 0 ELSE 1 END, QueueNumber ASC;
            """;
        command.Parameters.AddWithValue("$today", today);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new QueueBoardItem(
                reader.GetInt64(0),
                reader.GetInt32(1),
                Enum.Parse<OrderStatus>(reader.GetString(2), true),
                reader.GetString(3)));
        }

        return results;
    }

    internal static async Task InsertEJournalAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string businessDate,
        string entryType,
        string referenceNumber,
        string contentText,
        long userId,
        string createdAt,
        CancellationToken cancellationToken)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO EJournalEntries (BusinessDate, EntryType, ReferenceNumber, ContentText, UserId, CreatedAt)
            VALUES ($date, $type, $ref, $content, $userId, $createdAt);
            """;
        cmd.Parameters.AddWithValue("$date", businessDate);
        cmd.Parameters.AddWithValue("$type", entryType);
        cmd.Parameters.AddWithValue("$ref", referenceNumber);
        cmd.Parameters.AddWithValue("$content", contentText.TrimEnd());
        cmd.Parameters.AddWithValue("$userId", userId);
        cmd.Parameters.AddWithValue("$createdAt", createdAt);
        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static async Task<List<ResolvedItem>> ResolveItemsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        IReadOnlyList<CheckoutItemRequest> items,
        CancellationToken cancellationToken)
    {
        var results = new List<ResolvedItem>(items.Count);
        foreach (var item in items)
        {
            if (item.Quantity <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(items), "Quantity must be greater than zero.");
            }

            await using var cmd = connection.CreateCommand();
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT GenericName, BrandName, Strength, UnitsPerPack, SellingPricePerBaseUnit, IsVatExempt, IsActive
                FROM Medicines
                WHERE Id = $id;
                """;
            cmd.Parameters.AddWithValue("$id", item.MedicineId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw new KeyNotFoundException($"Medicine {item.MedicineId} was not found.");
            }

            var isActive = reader.GetInt32(6) == 1;
            if (!isActive)
            {
                throw new InvalidOperationException($"Medicine {item.MedicineId} is inactive.");
            }

            var generic = reader.GetString(0);
            var brand = reader.GetString(1);
            var strength = reader.GetString(2);
            var unitsPerPack = reader.GetInt32(3);
            var unitPrice = reader.GetDecimal(4);
            var isVatExempt = reader.GetInt32(5) == 1;
            var baseQty = item.IsPackUnit ? PackUnitConverter.ToBaseUnits(item.Quantity, unitsPerPack) : item.Quantity;

            results.Add(new ResolvedItem(item.MedicineId, $"{generic} ({brand}) {strength}", unitPrice, baseQty, isVatExempt));
        }

        return results;
    }

    private static async Task<OrderDetail?> LoadOrderDetailAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        long orderId,
        CancellationToken cancellationToken)
    {
        OrderDetail? header = null;
        await using (var cmd = connection.CreateCommand())
        {
            cmd.Transaction = transaction;
            cmd.CommandText = """
                SELECT o.Id, o.InvoiceNumber, o.ManualInvoiceNumber, o.BirInvoiceSequence, o.QueueNumber,
                       o.PatientName, o.DoctorName, o.DoctorLicense,
                       o.DiscountType, o.DiscountIdNumber, o.DiscountHolderName,
                       o.SubtotalAmount, o.DiscountAmount, o.VatableSales, o.VatExemptSales, o.ZeroRatedSales, o.VatAmount, o.TotalAmount,
                       o.PaymentStatus, o.OrderStatus, o.CashierUserId, u.Username,
                       o.BuyerName, o.BuyerAddress, o.BuyerTin,
                       o.ReprintCount, o.VoidReason, o.VoidedAt,
                       COALESCE(p.PaymentMethod, 'Cash'), COALESCE(p.AmountTendered, 0), COALESCE(p.ChangeGiven, 0),
                       o.CreatedAt
                FROM Orders o
                JOIN Users u ON u.Id = o.CashierUserId
                LEFT JOIN Payments p ON p.Id = (
                    SELECT MAX(p2.Id) FROM Payments p2 WHERE p2.OrderId = o.Id
                )
                WHERE o.Id = $id
                LIMIT 1;
                """;
            cmd.Parameters.AddWithValue("$id", orderId);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                return null;
            }

            var paymentStatus = Enum.TryParse<PaymentStatus>(reader.GetString(18), true, out var ps) ? ps : PaymentStatus.Unpaid;
            header = new OrderDetail(
                Id: reader.GetInt64(0),
                InvoiceNumber: reader.GetString(1),
                ManualInvoiceNumber: reader.GetString(2),
                BirInvoiceSequence: reader.IsDBNull(3) ? null : reader.GetInt64(3),
                QueueNumber: reader.GetInt32(4),
                PatientName: reader.GetString(5),
                DoctorName: reader.GetString(6),
                DoctorLicense: reader.GetString(7),
                DiscountType: Enum.TryParse<DiscountType>(reader.GetString(8), true, out var dt) ? dt : DiscountType.None,
                DiscountIdNumber: reader.GetString(9),
                DiscountHolderName: reader.GetString(10),
                SubtotalAmount: reader.GetDecimal(11),
                DiscountAmount: reader.GetDecimal(12),
                VatableSales: reader.GetDecimal(13),
                VatExemptSales: reader.GetDecimal(14),
                ZeroRatedSales: reader.GetDecimal(15),
                VatAmount: reader.GetDecimal(16),
                TotalAmount: reader.GetDecimal(17),
                PaymentStatus: paymentStatus,
                OrderStatus: Enum.Parse<OrderStatus>(reader.GetString(19), true),
                CashierUserId: reader.GetInt64(20),
                CashierUsername: reader.GetString(21),
                BuyerName: reader.GetString(22),
                BuyerAddress: reader.GetString(23),
                BuyerTin: reader.GetString(24),
                ReprintCount: reader.GetInt32(25),
                VoidReason: reader.GetString(26),
                VoidedAt: reader.IsDBNull(27) ? null : reader.GetString(27),
                PaymentMethod: Enum.TryParse<PaymentMethod>(reader.GetString(28), true, out var pm) ? pm : PaymentMethod.Cash,
                AmountTendered: paymentStatus == PaymentStatus.Paid ? reader.GetDecimal(29) : 0m,
                ChangeGiven: paymentStatus == PaymentStatus.Paid ? reader.GetDecimal(30) : 0m,
                CreatedAt: reader.GetString(31),
                Items: []);
        }

        var lines = new List<OrderLineDetail>();
        await using (var lineCmd = connection.CreateCommand())
        {
            lineCmd.Transaction = transaction;
            lineCmd.CommandText = """
                SELECT oi.Id, oi.MedicineId, m.GenericName || ' (' || m.BrandName || ')', m.Strength,
                       m.BaseUnit, m.IsVatExempt, oi.BatchId, b.BatchNumber, b.ExpiryDate,
                       oi.QuantityInBaseUnits, oi.UnitPrice, oi.Subtotal
                FROM OrderItems oi
                JOIN Medicines m ON m.Id = oi.MedicineId
                JOIN MedicineBatches b ON b.Id = oi.BatchId
                WHERE oi.OrderId = $id
                ORDER BY oi.Id ASC;
                """;
            lineCmd.Parameters.AddWithValue("$id", orderId);
            await using var reader = await lineCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                lines.Add(new OrderLineDetail(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetInt32(5) == 1,
                    reader.GetInt64(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    reader.GetInt32(9),
                    reader.GetDecimal(10),
                    reader.GetDecimal(11)));
            }
        }

        return header with { Items = lines };
    }

    private sealed record ResolvedItem(
        long MedicineId,
        string DisplayName,
        decimal UnitPrice,
        int QuantityInBaseUnits,
        bool IsVatExempt);
}
