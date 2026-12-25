using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using POS.Data;
using POS.Hardware.Printing;
using POS.Hardware.Speech;
using POS.Shared;

namespace POS.WebApp;

public sealed record PosServerOptions(
    string DataDirectory,
    int Port = 5050,
    bool BindAllInterfaces = true,
    bool SeedDemoData = true);

public sealed class PosWebHost(PosServerOptions options) : IAsyncDisposable
{
    private WebApplication? _app;
    private int _activePort = options.Port;
    private readonly PosSessionManager _sessions = new();
    private readonly QueueAnnouncer _announcer = new();

    public string DataDirectory { get; } = Path.GetFullPath(options.DataDirectory);
    public string DatabasePath => Path.Combine(DataDirectory, "pharmacy-pos.db");
    public string SpoolDirectory => Path.Combine(DataDirectory, "print-spool");
    public string BackupDirectory => Path.Combine(DataDirectory, "backups");
    public string EJournalDirectory => Path.Combine(DataDirectory, "ejournals");
    public bool IsRunning => _app is not null;
    public int ActivePort => _activePort;
    public string LocalUrl => $"http://localhost:{_activePort}";
    public IReadOnlyList<string> LanUrls => GetLanUrls(_activePort);

    public string ConnectionString => new SqliteConnectionStringBuilder
    {
        DataSource = DatabasePath,
        Cache = SqliteCacheMode.Shared
    }.ToString();

    public event Action<string>? LogReceived;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (_app is not null)
        {
            return;
        }

        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(SpoolDirectory);
        Directory.CreateDirectory(BackupDirectory);
        Directory.CreateDirectory(EJournalDirectory);

        var connStr = ConnectionString;
        if (await DatabaseInitializer.IsInitializedAsync(connStr, cancellationToken).ConfigureAwait(false))
        {
            // Ensure schema migrations & new tables/triggers exist on pre-existing DBs
            await DatabaseInitializer.InitializeAsync(connStr, cancellationToken: cancellationToken).ConfigureAwait(false);
            if (options.SeedDemoData)
            {
                await DemoDataSeeder.SeedIfDatabaseIsEmptyAsync(connStr, cancellationToken).ConfigureAwait(false);
            }
            Log("Existing database verified and migrated.");
        }
        else
        {
            Log("Database not yet initialized. Waiting for first-run admin setup (/api/setup or Setup Form).");
        }

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            var address = options.BindAllInterfaces ? IPAddress.Any : IPAddress.Loopback;
            kestrel.Listen(address, options.Port);
        });

        builder.Services.ConfigureHttpJsonOptions(json =>
        {
            json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
        });

        var authService = new AuthService(connStr);
        var catalogService = new MedicineCatalogService(connStr);
        var inventoryService = new InventoryService(connStr);
        var settingsService = new SettingsService(connStr);
        var checkoutService = new CheckoutService(connStr);
        var reportingService = new BirReportingService(connStr);
        var printerService = new PrinterService(SpoolDirectory);

        var app = builder.Build();
        var wwwroot = ResolveWwwRoot();
        var fileProvider = new PhysicalFileProvider(wwwroot);

        app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = fileProvider });
        app.UseStaticFiles(new StaticFileOptions { FileProvider = fileProvider });

        app.Use(async (ctx, next) =>
        {
            try
            {
                await next(ctx).ConfigureAwait(false);
            }
            catch (InsufficientStockException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
            catch (KeyNotFoundException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
            catch (InvalidOperationException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status409Conflict;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
            catch (PlatformNotSupportedException ex)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log($"API ERROR {ctx.Request.Method} {ctx.Request.Path}: {ex.Message}");
                ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await ctx.Response.WriteAsJsonAsync(new { error = ex.Message }).ConfigureAwait(false);
            }
        });

        UserAccount? GetUser(HttpContext ctx) =>
            _sessions.Validate(ctx.Request.Cookies.TryGetValue(PosSessionManager.CookieName, out var token) ? token : null);

        IResult? RequireAuth(HttpContext ctx, out UserAccount user, params UserRole[] allowedRoles)
        {
            var current = GetUser(ctx);
            if (current is null)
            {
                user = default!;
                return Results.Json(new { error = "Authentication required." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            if (allowedRoles.Length > 0 && !allowedRoles.Contains(current.Role))
            {
                user = current;
                return Results.Json(new { error = "Insufficient permissions for this action." }, statusCode: StatusCodes.Status403Forbidden);
            }

            user = current;
            return null;
        }

        // -------- Health & First-Run Setup --------
        app.MapGet("/api/health", async (CancellationToken ct) =>
        {
            var initialized = await DatabaseInitializer.IsInitializedAsync(connStr, ct).ConfigureAwait(false);
            var birEnabled = false;
            var storeName = "PharmacyPOS Clinic & Drugstore";
            if (initialized)
            {
                var settings = await settingsService.GetSettingsAsync(ct).ConfigureAwait(false);
                birEnabled = settings.BirPosModeEnabled;
                storeName = settings.StoreName;
            }

            return Results.Ok(new
            {
                status = "ok",
                version = "1.0.0",
                initialized,
                birModeEnabled = birEnabled,
                storeName,
                serverTime = DateTimeOffset.UtcNow.ToString("O")
            });
        });

        app.MapPost("/api/setup", async (SetupRequest req, CancellationToken ct) =>
        {
            if (await DatabaseInitializer.IsInitializedAsync(connStr, ct).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "PharmacyPOS is already initialized." });
            }

            await DatabaseInitializer.InitializeAsync(connStr, req.AdminPassword, ct).ConfigureAwait(false);
            if (options.SeedDemoData)
            {
                await DemoDataSeeder.SeedIfDatabaseIsEmptyAsync(connStr, ct).ConfigureAwait(false);
            }

            Log("First-run admin account created and database initialized via web setup.");
            return Results.Ok(new { message = "Database initialized successfully. You can now sign in as 'admin'." });
        });

        // -------- Auth --------
        app.MapPost("/api/auth/login", async (LoginRequest req, HttpContext ctx, CancellationToken ct) =>
        {
            if (!await DatabaseInitializer.IsInitializedAsync(connStr, ct).ConfigureAwait(false))
            {
                return Results.Conflict(new { error = "System is not initialized yet. Complete first-run setup first." });
            }

            var user = await authService.AuthenticateAsync(req.Username, req.Password, ct).ConfigureAwait(false);
            if (user is null)
            {
                return Results.Json(new { error = "Invalid username or password." }, statusCode: StatusCodes.Status401Unauthorized);
            }

            var token = _sessions.CreateSession(user);
            ctx.Response.Cookies.Append(PosSessionManager.CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Path = "/"
            });
            Log($"User '{user.Username}' ({user.Role}) signed in.");
            return Results.Ok(user);
        });

        app.MapPost("/api/auth/logout", (HttpContext ctx) =>
        {
            if (ctx.Request.Cookies.TryGetValue(PosSessionManager.CookieName, out var token))
            {
                _sessions.Revoke(token);
            }
            ctx.Response.Cookies.Delete(PosSessionManager.CookieName, new CookieOptions { Path = "/" });
            return Results.Ok(new { message = "Signed out." });
        });

        app.MapGet("/api/auth/me", (HttpContext ctx) =>
        {
            var err = RequireAuth(ctx, out var user);
            return err ?? Results.Ok(user);
        });

        // -------- Medicines --------
        app.MapGet("/api/medicines", async (HttpContext ctx, string? q, bool? includeInactive, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            return Results.Ok(await catalogService.SearchMedicinesAsync(q, includeInactive ?? false, ct).ConfigureAwait(false));
        });

        app.MapGet("/api/medicines/barcode/{code}", async (HttpContext ctx, string code, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            var med = await catalogService.GetByBarcodeAsync(code, ct).ConfigureAwait(false);
            return med is null ? Results.NotFound(new { error = $"Barcode '{code}' not found." }) : Results.Ok(med);
        });

        app.MapPost("/api/medicines", async (HttpContext ctx, MedicineUpsertRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var id = await catalogService.CreateMedicineAsync(req, user.Id, ct).ConfigureAwait(false);
            return Results.Ok(new { id });
        });

        app.MapPut("/api/medicines/{id:long}", async (HttpContext ctx, long id, MedicineUpsertRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            await catalogService.UpdateMedicineAsync(id, req, user.Id, ct).ConfigureAwait(false);
            return Results.Ok(new { id });
        });

        app.MapGet("/api/medicines/{id:long}/batches", async (HttpContext ctx, long id, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            return Results.Ok(await catalogService.ListBatchesAsync(id, ct).ConfigureAwait(false));
        });

        app.MapGet("/api/stock/movements", async (HttpContext ctx, long? medicineId, int? limit, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            return Results.Ok(await catalogService.ListStockMovementsAsync(medicineId, limit ?? 100, ct).ConfigureAwait(false));
        });

        // -------- Inventory Operations --------
        app.MapPost("/api/inventory/receive", async (HttpContext ctx, ReceiveGoodsRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var expiry = DateOnly.ParseExact(req.ExpiryDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
            var batchId = await inventoryService.ReceiveGoodsAsync(
                req.MedicineId, req.BatchNumber, expiry, req.PackCount, req.UnitsPerPack,
                req.CostPricePerBaseUnit, req.ShelfLocation, req.GrnNumber, user.Id, ct).ConfigureAwait(false);
            Log($"GRN {req.GrnNumber}: Received batch #{batchId} ({req.BatchNumber}) for medicine #{req.MedicineId}.");
            return Results.Ok(new { batchId });
        });

        app.MapGet("/api/inventory/expiry-alerts", async (HttpContext ctx, int? days, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            var horizon = days is 30 or 60 or 90 ? days.Value : 90;
            return Results.Ok(await inventoryService.GetExpiryAlertsAsync(horizon, ct).ConfigureAwait(false));
        });

        app.MapPost("/api/inventory/quarantine", async (HttpContext ctx, QuarantineRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            await inventoryService.QuarantineBatchAsync(req.BatchNumber, req.Reason, user.Id, ct).ConfigureAwait(false);
            Log($"Quarantined batch '{req.BatchNumber}': {req.Reason}");
            return Results.Ok(new { message = $"Batch '{req.BatchNumber}' quarantined." });
        });

        app.MapPost("/api/inventory/adjust", async (HttpContext ctx, AdjustBatchRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            await inventoryService.AdjustBatchCountAsync(req.BatchId, req.PhysicalCount, req.Reason, user.Id, ct).ConfigureAwait(false);
            Log($"Adjusted batch #{req.BatchId} to {req.PhysicalCount} ({req.Reason}).");
            return Results.Ok(new { message = "Batch count updated." });
        });

        // -------- Checkout & Orders --------
        app.MapPost("/api/orders/preview-tax", async (HttpContext ctx, CheckoutRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            return Results.Ok(await checkoutService.PreviewTaxAsync(req, ct).ConfigureAwait(false));
        });

        app.MapPost("/api/orders", async (HttpContext ctx, CheckoutRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user);
            if (err is not null) return err;
            // Cashiers ALWAYS send orders to the Admin queue unpaid.
            if (user.Role == UserRole.Cashier)
            {
                req = req with { PayImmediately = false };
            }
            var order = await checkoutService.CreateOrderAsync(req, user.Id, ct).ConfigureAwait(false);
            Log(order.PaymentStatus == PaymentStatus.Paid
                ? $"Order {order.InvoiceNumber} (Q#{order.QueueNumber}, Total=PHP {order.TotalAmount:N2}) created & paid by {user.Username}."
                : $"Order {order.InvoiceNumber} (Q#{order.QueueNumber}, Total=PHP {order.TotalAmount:N2}) sent to Admin queue by {user.Username}.");
            return Results.Ok(order);
        });

        app.MapPost("/api/orders/{id:long}/tender", async (HttpContext ctx, long id, TenderOrderRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin);
            if (err is not null) return err;
            var order = await checkoutService.TenderOrderAsync(id, req, user.Id, ct).ConfigureAwait(false);
            Log($"Tendered {order.InvoiceNumber} (Q#{order.QueueNumber}): {order.PaymentMethod} PHP {order.AmountTendered:N2}, Change PHP {order.ChangeGiven:N2}, Status={order.OrderStatus} by {user.Username}.");
            return Results.Ok(order);
        });

        app.MapGet("/api/orders", async (HttpContext ctx, string? date, string? status, int? limit, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            DateOnly? parsedDate = DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
            OrderStatus? parsedStatus = Enum.TryParse<OrderStatus>(status, true, out var s) ? s : null;
            return Results.Ok(await checkoutService.ListOrdersAsync(parsedDate, parsedStatus, limit ?? 100, ct).ConfigureAwait(false));
        });

        app.MapGet("/api/orders/{id:long}", async (HttpContext ctx, long id, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            var order = await checkoutService.GetOrderDetailAsync(id, ct).ConfigureAwait(false);
            return order is null ? Results.NotFound(new { error = "Order not found." }) : Results.Ok(order);
        });

        app.MapPost("/api/orders/{id:long}/void", async (HttpContext ctx, long id, VoidOrderRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin);
            if (err is not null) return err;
            var order = await checkoutService.VoidOrderAsync(id, req.Reason, user.Id, ct).ConfigureAwait(false);
            Log($"Order {order.InvoiceNumber} VOIDED by {user.Username}: {req.Reason}");
            return Results.Ok(order);
        });

        app.MapPost("/api/orders/{id:long}/queue-status", async (HttpContext ctx, long id, QueueStatusRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var order = await checkoutService.UpdateQueueStatusAsync(id, req.Status, user.Id, ct).ConfigureAwait(false);
            return Results.Ok(order);
        });

        app.MapPost("/api/orders/{id:long}/print-invoice", async (HttpContext ctx, long id, bool? reprint, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user);
            if (err is not null) return err;
            var settings = await settingsService.GetSettingsAsync(ct).ConfigureAwait(false);
            if (!settings.BirPosModeEnabled)
            {
                return Results.Conflict(new
                {
                    error = "BIR POS Mode is currently hidden/disabled. Do not print thermal sales invoices until BIR PTU is issued. Use handwritten manual BIR booklet invoices."
                });
            }

            var existing = await checkoutService.GetOrderDetailAsync(id, ct).ConfigureAwait(false);
            if (existing is null) return Results.NotFound(new { error = "Order not found." });

            var isReprint = (reprint ?? false) || existing.ReprintCount > 0;
            var targetOrder = isReprint
                ? await checkoutService.RecordReprintAsync(id, user.Id, ct).ConfigureAwait(false)
                : existing;
            await printerService.PrintInvoiceAsync(targetOrder, settings, isReprint, ct).ConfigureAwait(false);
            Log($"Printed BIR Sales Invoice {targetOrder.InvoiceNumber} (reprint={isReprint}).");
            return Results.Ok(new { message = $"Invoice {targetOrder.InvoiceNumber} sent to printer.", reprint = isReprint });
        });

        app.MapPost("/api/orders/{id:long}/print-queue", async (HttpContext ctx, long id, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            var settings = await settingsService.GetSettingsAsync(ct).ConfigureAwait(false);
            var order = await checkoutService.GetOrderDetailAsync(id, ct).ConfigureAwait(false);
            if (order is null) return Results.NotFound(new { error = "Order not found." });
            await printerService.PrintQueueTicketAsync(order, settings, ct).ConfigureAwait(false);
            return Results.Ok(new { message = $"Queue ticket #{order.QueueNumber} sent to printer." });
        });

        // -------- Queue Board (Public read-only, no PHI or prices) --------
        app.MapGet("/api/queue/board", async (CancellationToken ct) =>
        {
            if (!await DatabaseInitializer.IsInitializedAsync(connStr, ct).ConfigureAwait(false))
            {
                return Results.Ok(Array.Empty<QueueBoardItem>());
            }
            return Results.Ok(await checkoutService.GetPublicQueueBoardAsync(ct).ConfigureAwait(false));
        });

        app.MapPost("/api/queue/{orderId:long}/announce", async (HttpContext ctx, long orderId, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var order = await checkoutService.UpdateQueueStatusAsync(orderId, OrderStatus.ReadyForPickup, user.Id, ct).ConfigureAwait(false);
            _announcer.AnnounceQueueNumber(order.QueueNumber);
            Log($"Announced Queue #{order.QueueNumber}.");
            return Results.Ok(order);
        });

        // -------- Reports & Hidden BIR Compliance --------
        app.MapGet("/api/reports/daily", async (HttpContext ctx, string? date, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var target = DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : DateOnly.FromDateTime(DateTime.UtcNow);
            return Results.Ok(await reportingService.GetDailySalesSummaryAsync(target, ct).ConfigureAwait(false));
        });

        app.MapGet("/api/reports/discounts", async (HttpContext ctx, string? from, string? to, string? type, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var fromDate = DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var f) ? f : today;
            var toDate = DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : today;
            DiscountType? filter = Enum.TryParse<DiscountType>(type, true, out var dt) ? dt : null;
            return Results.Ok(await reportingService.GetStatutoryDiscountReportAsync(fromDate, toDate, filter, ct).ConfigureAwait(false));
        });

        app.MapGet("/api/reports/audit", async (HttpContext ctx, int? limit, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin);
            if (err is not null) return err;
            return Results.Ok(await reportingService.ListAuditLogsAsync(limit ?? 150, ct).ConfigureAwait(false));
        });

        app.MapPost("/api/bir/readings", async (HttpContext ctx, GenerateReadingRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            DateOnly? d = DateOnly.TryParseExact(req.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
                ? parsed : null;
            var reading = await reportingService.GenerateReadingAsync(req.ReadingType, user.Id, d, ct).ConfigureAwait(false);
            if (req.Print)
            {
                var settings = await settingsService.GetSettingsAsync(ct).ConfigureAwait(false);
                if (settings.PrinterTransport != PrinterTransportType.Disabled)
                {
                    await printerService.PrintReadingAsync(reading, settings, ct).ConfigureAwait(false);
                }
            }
            Log($"Generated {reading.ReadingType} #{reading.Id} for {reading.BusinessDate}.");
            return Results.Ok(reading);
        });

        app.MapGet("/api/bir/ejournal", async (HttpContext ctx, string? date, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin, UserRole.Pharmacist);
            if (err is not null) return err;
            var target = DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : DateOnly.FromDateTime(DateTime.UtcNow);
            var text = await reportingService.ExportDailyEJournalTextAsync(target, ct).ConfigureAwait(false);
            var bytes = Encoding.UTF8.GetBytes(text);
            return Results.File(bytes, "text/plain; charset=utf-8", $"ejournal-{target:yyyy-MM-dd}.txt");
        });

        // -------- Settings, Backup, Test Print --------
        app.MapGet("/api/settings", async (HttpContext ctx, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _);
            if (err is not null) return err;
            return Results.Ok(await settingsService.GetSettingsAsync(ct).ConfigureAwait(false));
        });

        app.MapPut("/api/settings", async (HttpContext ctx, AppConfigSettings req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin);
            if (err is not null) return err;
            var saved = await settingsService.SaveSettingsAsync(req, user.Id, ct).ConfigureAwait(false);
            Log($"Settings updated by {user.Username} (BirMode={saved.BirPosModeEnabled}, Printer={saved.PrinterTransport}).");
            return Results.Ok(saved);
        });

        app.MapPost("/api/settings/test-print", async (HttpContext ctx, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin);
            if (err is not null) return err;
            var settings = await settingsService.GetSettingsAsync(ct).ConfigureAwait(false);
            await printerService.TestPrintAsync(settings, ct).ConfigureAwait(false);
            Log($"Printer test slip sent via {settings.PrinterTransport}.");
            return Results.Ok(new { message = $"Test slip sent via {settings.PrinterTransport}." });
        });

        app.MapPost("/api/settings/backup", async (HttpContext ctx, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin);
            if (err is not null) return err;
            var backupPath = await BackupNowAsync(ct).ConfigureAwait(false);
            return Results.Ok(new { path = backupPath, fileName = Path.GetFileName(backupPath) });
        });

        // -------- Users --------
        app.MapGet("/api/users", async (HttpContext ctx, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out _, UserRole.Admin);
            if (err is not null) return err;
            return Results.Ok(await authService.ListUsersAsync(ct).ConfigureAwait(false));
        });

        app.MapPost("/api/users", async (HttpContext ctx, CreateUserRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin);
            if (err is not null) return err;
            var created = await authService.CreateUserAsync(req.Username, req.Password, req.Role, user.Id, ct).ConfigureAwait(false);
            Log($"Created user '{created.Username}' ({created.Role}).");
            return Results.Ok(created);
        });

        app.MapPut("/api/users/{id:long}/status", async (HttpContext ctx, long id, UserStatusRequest req, CancellationToken ct) =>
        {
            var err = RequireAuth(ctx, out var user, UserRole.Admin);
            if (err is not null) return err;
            await authService.SetUserActiveAsync(id, req.IsActive, user.Id, ct).ConfigureAwait(false);
            return Results.Ok(new { id, req.IsActive });
        });

        // -------- Page Routes --------
        app.MapGet("/queue", () => Results.File(Path.Combine(wwwroot, "queue.html"), "text/html; charset=utf-8"));
        app.MapFallback(() => Results.File(Path.Combine(wwwroot, "index.html"), "text/html; charset=utf-8"));

        await app.StartAsync(cancellationToken).ConfigureAwait(false);

        var server = app.Services.GetRequiredService<IServer>();
        var addresses = server.Features.Get<IServerAddressesFeature>()?.Addresses;
        if (addresses is not null)
        {
            foreach (var addr in addresses)
            {
                if (Uri.TryCreate(addr, UriKind.Absolute, out var uri))
                {
                    _activePort = uri.Port;
                    break;
                }
            }
        }

        _app = app;
        Log($"PharmacyPOS Server started at {LocalUrl}");
        if (options.BindAllInterfaces)
        {
            foreach (var lan in LanUrls)
            {
                Log($"LAN URL: {lan}");
            }
        }
    }

    public async Task<string> BackupNowAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(BackupDirectory);
        var fileName = $"pharmacy-pos-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db";
        var dest = Path.Combine(BackupDirectory, fileName);
        await DatabaseInitializer.BackupDatabaseAsync(ConnectionString, dest, cancellationToken).ConfigureAwait(false);
        Log($"Database backed up to {dest}");
        return dest;
    }

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_app is null)
        {
            return;
        }

        var app = _app;
        _app = null;
        await app.StopAsync(cancellationToken).ConfigureAwait(false);
        await app.DisposeAsync().ConfigureAwait(false);
        Log("PharmacyPOS Server stopped.");
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync().ConfigureAwait(false);
    }

    private void Log(string message)
    {
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        LogReceived?.Invoke(line);
    }

    private static string ResolveWwwRoot()
    {
        var baseDir = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        if (Directory.Exists(baseDir))
        {
            return baseDir;
        }

        var current = Path.Combine(Directory.GetCurrentDirectory(), "wwwroot");
        if (Directory.Exists(current))
        {
            return current;
        }

        Directory.CreateDirectory(baseDir);
        return baseDir;
    }

    private static List<string> GetLanUrls(int port)
    {
        var urls = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                foreach (var ip in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ip.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip.Address))
                    {
                        urls.Add($"http://{ip.Address}:{port}");
                    }
                }
            }
        }
        catch
        {
            // Ignore network enumeration issues
        }

        return urls;
    }

    private sealed record SetupRequest(string AdminPassword);
    private sealed record LoginRequest(string Username, string Password);
    private sealed record ReceiveGoodsRequest(
        long MedicineId,
        string BatchNumber,
        string ExpiryDate,
        int PackCount,
        int UnitsPerPack,
        decimal CostPricePerBaseUnit,
        string ShelfLocation,
        string GrnNumber);
    private sealed record QuarantineRequest(string BatchNumber, string Reason);
    private sealed record AdjustBatchRequest(long BatchId, int PhysicalCount, StockAdjustmentReason Reason);
    private sealed record VoidOrderRequest(string Reason);
    private sealed record QueueStatusRequest(OrderStatus Status);
    private sealed record GenerateReadingRequest(ReadingType ReadingType, string? Date, bool Print = false);
    private sealed record CreateUserRequest(string Username, string Password, UserRole Role);
    private sealed record UserStatusRequest(bool IsActive);
}
