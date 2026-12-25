using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using POS.WebApp;
using Xunit;

namespace POS.Tests;

public sealed class WebHostApiTests
{
    [Fact]
    public async Task WebHost_EnforcesCashierQueueOnly_AndAdminUnifiedTenderChangeBillsFlow()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"pharmacy-web-test-{Guid.NewGuid():N}");
        await using var host = new PosWebHost(new PosServerOptions(dataDir, Port: 0, BindAllInterfaces: false, SeedDemoData: true));
        try
        {
            await host.StartAsync();

            var adminHandler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
            using var adminClient = new HttpClient(adminHandler) { BaseAddress = new Uri(host.LocalUrl) };

            var cashierHandler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
            using var cashierClient = new HttpClient(cashierHandler) { BaseAddress = new Uri(host.LocalUrl) };

            // 1. Health shows uninitialized
            var health1 = await adminClient.GetFromJsonAsync<JsonElement>("/api/health");
            Assert.Equal("ok", health1.GetProperty("status").GetString());
            Assert.False(health1.GetProperty("initialized").GetBoolean());
            Assert.False(health1.GetProperty("birModeEnabled").GetBoolean());

            // 2. Protected route returns 401 before login
            Assert.Equal(HttpStatusCode.Unauthorized, (await adminClient.GetAsync("/api/medicines")).StatusCode);

            // 3. First-run setup + Admin login + Create Cashier user
            Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/setup", new { adminPassword = "StrongAdminPass123!" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "StrongAdminPass123!" })).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/users", new { username = "cashier1", password = "CashierPassword123!", role = "Cashier" })).StatusCode);

            // 4. Cashier signs in and sends an order to the queue (even if payImmediately=true is sent, API forces unpaid!)
            Assert.Equal(HttpStatusCode.OK, (await cashierClient.PostAsJsonAsync("/api/auth/login", new { username = "cashier1", password = "CashierPassword123!" })).StatusCode);
            var meds = await cashierClient.GetFromJsonAsync<JsonElement>("/api/medicines");
            var firstMedId = meds[0].GetProperty("id").GetInt64();

            var orderRes = await cashierClient.PostAsJsonAsync("/api/orders", new
            {
                items = new[] { new { medicineId = firstMedId, quantity = 10, isPackUnit = false } },
                payImmediately = true,
                paymentMethod = "Cash",
                amountTendered = 100
            });
            Assert.Equal(HttpStatusCode.OK, orderRes.StatusCode);
            var orderJson = await orderRes.Content.ReadFromJsonAsync<JsonElement>();
            var orderId = orderJson.GetProperty("id").GetInt64();
            Assert.Equal("Unpaid", orderJson.GetProperty("paymentStatus").GetString());
            Assert.Equal("Pending", orderJson.GetProperty("orderStatus").GetString());

            // 5. Cashier is strictly blocked (403) from admin actions
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.PostAsJsonAsync($"/api/orders/{orderId}/tender", new { paymentMethod = "Cash", amountTendered = 100 })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.PostAsJsonAsync($"/api/orders/{orderId}/void", new { reason = "test" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.PostAsJsonAsync($"/api/orders/{orderId}/queue-status", new { status = "Completed" })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.GetAsync("/api/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.GetAsync("/api/reports/daily")).StatusCode);

            // 6. Admin cannot mark unpaid order Completed before tender
            var prematureComplete = await adminClient.PostAsJsonAsync($"/api/orders/{orderId}/queue-status", new { status = "Completed" });
            Assert.Equal(HttpStatusCode.Conflict, prematureComplete.StatusCode);

            // 7. Admin tenders PHP 20, then changes bill to PHP 100 and completes
            var tender1 = await adminClient.PostAsJsonAsync($"/api/orders/{orderId}/tender", new
            {
                paymentMethod = "Cash",
                amountTendered = 20,
                manualInvoiceNumber = "SI-BOOKLET-001",
                completeImmediately = false
            });
            Assert.Equal(HttpStatusCode.OK, tender1.StatusCode);
            var t1Json = await tender1.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Paid", t1Json.GetProperty("paymentStatus").GetString());
            Assert.Equal(19m, t1Json.GetProperty("changeGiven").GetDecimal());

            var tender2 = await adminClient.PostAsJsonAsync($"/api/orders/{orderId}/tender", new
            {
                paymentMethod = "Cash",
                amountTendered = 100,
                completeImmediately = true
            });
            Assert.Equal(HttpStatusCode.OK, tender2.StatusCode);
            var t2Json = await tender2.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Completed", t2Json.GetProperty("orderStatus").GetString());
            Assert.Equal(99m, t2Json.GetProperty("changeGiven").GetDecimal());

            // 8. Printing official thermal invoice in Core Mode is still blocked with 409 Conflict
            Assert.Equal(HttpStatusCode.Conflict, (await adminClient.PostAsync($"/api/orders/{orderId}/print-invoice", null)).StatusCode);

            // 9. Shortcut keys API: GET returns 12 defaults, Admin can customize, Cashier gets 403
            var loadedSettings = await adminClient.GetFromJsonAsync<JsonElement>("/api/settings");
            Assert.Equal("FocusBarcode", loadedSettings.GetProperty("shortcutKeys").GetProperty("F1").GetString());
            Assert.Equal("SubmitOrComplete", loadedSettings.GetProperty("shortcutKeys").GetProperty("F12").GetString());
            var updatedPayload = JsonSerializer.Deserialize<Dictionary<string, object>>(loadedSettings.GetRawText())!;
            updatedPayload["shortcutKeys"] = new Dictionary<string, string> { ["F1"] = "FocusSearch", ["F12"] = "MarkCompleted" };
            Assert.Equal(HttpStatusCode.Forbidden, (await cashierClient.PutAsJsonAsync("/api/settings", updatedPayload)).StatusCode);
            var putRes = await adminClient.PutAsJsonAsync("/api/settings", updatedPayload);
            Assert.Equal(HttpStatusCode.OK, putRes.StatusCode);
            var savedSettings = await putRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("FocusSearch", savedSettings.GetProperty("shortcutKeys").GetProperty("F1").GetString());
            Assert.Equal("MarkCompleted", savedSettings.GetProperty("shortcutKeys").GetProperty("F12").GetString());

            // 10. Create a second queued order to verify public queue board works
            var order2Res = await cashierClient.PostAsJsonAsync("/api/orders", new
            {
                items = new[] { new { medicineId = firstMedId, quantity = 2, isPackUnit = false } }
            });
            Assert.Equal(HttpStatusCode.OK, order2Res.StatusCode);

            using var anonClient = new HttpClient { BaseAddress = new Uri(host.LocalUrl) };
            var queueBoard = await anonClient.GetFromJsonAsync<JsonElement>("/api/queue/board");
            Assert.Equal(1, queueBoard.GetArrayLength());
            Assert.Equal(2, queueBoard[0].GetProperty("queueNumber").GetInt32());
        }
        finally
        {
            await host.StopAsync();
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
        }
    }
}
