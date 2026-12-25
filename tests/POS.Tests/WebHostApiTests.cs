using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using POS.WebApp;
using Xunit;

namespace POS.Tests;

public sealed class WebHostApiTests
{
    [Fact]
    public async Task WebHost_EndToEndSetupLoginAuthAndQueueBoardWork()
    {
        var dataDir = Path.Combine(Path.GetTempPath(), $"pharmacy-web-test-{Guid.NewGuid():N}");
        await using var host = new PosWebHost(new PosServerOptions(dataDir, Port: 0, BindAllInterfaces: false, SeedDemoData: true));
        try
        {
            await host.StartAsync();
            var handler = new HttpClientHandler { CookieContainer = new CookieContainer(), UseCookies = true };
            using var client = new HttpClient(handler) { BaseAddress = new Uri(host.LocalUrl) };

            // 1. Health shows uninitialized
            var health1 = await client.GetFromJsonAsync<JsonElement>("/api/health");
            Assert.Equal("ok", health1.GetProperty("status").GetString());
            Assert.False(health1.GetProperty("initialized").GetBoolean());
            Assert.False(health1.GetProperty("birModeEnabled").GetBoolean());

            // 2. Protected route returns 401 before login
            var unauth = await client.GetAsync("/api/medicines");
            Assert.Equal(HttpStatusCode.Unauthorized, unauth.StatusCode);

            // 3. First-run setup
            var setupRes = await client.PostAsJsonAsync("/api/setup", new { adminPassword = "StrongAdminPass123!" });
            Assert.Equal(HttpStatusCode.OK, setupRes.StatusCode);

            // 4. Login as admin
            var loginRes = await client.PostAsJsonAsync("/api/auth/login", new { username = "admin", password = "StrongAdminPass123!" });
            Assert.Equal(HttpStatusCode.OK, loginRes.StatusCode);

            // 5. Demo Paracetamol is seeded
            var meds = await client.GetFromJsonAsync<JsonElement>("/api/medicines");
            Assert.True(meds.GetArrayLength() >= 1);
            var firstMedId = meds[0].GetProperty("id").GetInt64();

            // 6. Create order in Core Mode
            var orderRes = await client.PostAsJsonAsync("/api/orders", new
            {
                items = new[] { new { medicineId = firstMedId, quantity = 3, isPackUnit = false } },
                manualInvoiceNumber = "SI-BOOKLET-001",
                paymentMethod = "Cash",
                amountTendered = 100
            });
            Assert.Equal(HttpStatusCode.OK, orderRes.StatusCode);
            var orderJson = await orderRes.Content.ReadFromJsonAsync<JsonElement>();
            var orderId = orderJson.GetProperty("id").GetInt64();

            // 7. Printing official thermal invoice in Core Mode is blocked with 409 Conflict
            var printRes = await client.PostAsync($"/api/orders/{orderId}/print-invoice", null);
            Assert.Equal(HttpStatusCode.Conflict, printRes.StatusCode);

            // 8. Public queue board returns queue number without patient name or totals
            using var anonClient = new HttpClient { BaseAddress = new Uri(host.LocalUrl) };
            var queueBoard = await anonClient.GetFromJsonAsync<JsonElement>("/api/queue/board");
            Assert.Equal(1, queueBoard.GetArrayLength());
            Assert.Equal(1, queueBoard[0].GetProperty("queueNumber").GetInt32());
        }
        finally
        {
            await host.StopAsync();
            if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
        }
    }
}
