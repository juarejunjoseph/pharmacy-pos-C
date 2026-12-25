using System.Globalization;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using POS.Shared;

namespace POS.Data;

public sealed class SettingsService(string connectionString)
{
    private readonly string _connectionString =
        !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new ArgumentException("A SQLite connection string is required.", nameof(connectionString));

    public async Task<AppConfigSettings> GetSettingsAsync(CancellationToken cancellationToken = default)
    {
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        return await LoadAsync(connection, null, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<AppConfigSettings> LoadAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken cancellationToken)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT Key, Value FROM AppSettings;";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        string GetStr(string key, string fallback = "") => map.TryGetValue(key, out var v) ? v : fallback;
        bool GetBool(string key, bool fallback = false) =>
            map.TryGetValue(key, out var v) ? v is "1" or "true" or "True" : fallback;
        int GetInt(string key, int fallback) =>
            map.TryGetValue(key, out var v) && int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : fallback;
        long GetLong(string key, long fallback) =>
            map.TryGetValue(key, out var v) && long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : fallback;
        decimal GetDec(string key, decimal fallback) =>
            map.TryGetValue(key, out var v) && decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed)
                ? parsed : fallback;
        var transport = Enum.TryParse<PrinterTransportType>(GetStr("PrinterTransport", "Disabled"), true, out var t)
            ? t : PrinterTransportType.Disabled;

        Dictionary<string, string>? parsedShortcuts = null;
        var shortcutJson = GetStr("ShortcutKeyMapJson");
        if (!string.IsNullOrWhiteSpace(shortcutJson))
        {
            try
            {
                parsedShortcuts = JsonSerializer.Deserialize<Dictionary<string, string>>(shortcutJson);
            }
            catch (JsonException)
            {
                parsedShortcuts = null;
            }
        }

        return new AppConfigSettings(
            StoreName: GetStr("StoreName", "PharmacyPOS Clinic & Drugstore"),
            StoreAddress: GetStr("StoreAddress"),
            StoreTin: GetStr("StoreTin"),
            StoreBranchCode: GetStr("StoreBranchCode", "00000"),
            StorePhone: GetStr("StorePhone"),
            VatRegistered: GetBool("VatRegistered", true),
            VatRate: GetDec("VatRate", 0.12m),
            BirPosModeEnabled: GetBool("BirPosModeEnabled", false),
            BirMinNumber: GetStr("BirMinNumber"),
            BirPtuNumber: GetStr("BirPtuNumber"),
            BirPtuDateIssued: GetStr("BirPtuDateIssued"),
            BirMachineSerial: GetStr("BirMachineSerial"),
            BirAccreditationNumber: GetStr("BirAccreditationNumber"),
            BirAccreditationDateIssued: GetStr("BirAccreditationDateIssued"),
            BirDeveloperName: GetStr("BirDeveloperName"),
            BirDeveloperAddress: GetStr("BirDeveloperAddress"),
            BirDeveloperTin: GetStr("BirDeveloperTin"),
            BirLastInvoiceSequence: GetLong("BirLastInvoiceSequence", 0),
            BirAccumulatingGrandTotal: GetDec("BirAccumulatingGrandTotal", 0m),
            BirResetCounter: GetInt("BirResetCounter", 0),
            PrinterTransport: transport,
            PrinterTarget: GetStr("PrinterTarget"),
            PrinterTcpPort: GetInt("PrinterTcpPort", 9100),
            PrinterSerialBaud: GetInt("PrinterSerialBaud", 9600),
            PrinterPaperWidthChars: Math.Clamp(GetInt("PrinterPaperWidthChars", 48), 32, 80),
            OpenCashDrawerOnPrint: GetBool("OpenCashDrawerOnPrint", false),
            ServerPort: Math.Clamp(GetInt("ServerPort", 5050), 1024, 65535),
            ShortcutKeys: PosShortcutDefaults.Normalize(parsedShortcuts));
    }

    public async Task<AppConfigSettings> SaveSettingsAsync(
        AppConfigSettings settings,
        long actorUserId,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        var now = DateTimeOffset.UtcNow.ToString("O");
        await using var connection =
            await SqliteConnectionFactory.OpenAsync(_connectionString, cancellationToken).ConfigureAwait(false);
        await using var transaction =
            (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        var previous = await LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);

        var normalizedShortcuts = PosShortcutDefaults.Normalize(settings.ShortcutKeys);
        var shortcutsJson = JsonSerializer.Serialize(normalizedShortcuts);
        var previousShortcutsJson = JsonSerializer.Serialize(PosShortcutDefaults.Normalize(previous.ShortcutKeys));

        // NOTE: BirLastInvoiceSequence, BirAccumulatingGrandTotal, and BirResetCounter are
        // intentionally NEVER overwritten by settings save (non-resettable BIR counters).
        (string Key, string Value)[] entries =
        [
            ("StoreName", settings.StoreName.Trim()),
            ("StoreAddress", settings.StoreAddress.Trim()),
            ("StoreTin", settings.StoreTin.Trim()),
            ("StoreBranchCode", settings.StoreBranchCode.Trim()),
            ("StorePhone", settings.StorePhone.Trim()),
            ("VatRegistered", settings.VatRegistered ? "1" : "0"),
            ("VatRate", Math.Clamp(settings.VatRate, 0m, 1m).ToString("0.00##", CultureInfo.InvariantCulture)),
            ("BirPosModeEnabled", settings.BirPosModeEnabled ? "1" : "0"),
            ("BirMinNumber", settings.BirMinNumber.Trim()),
            ("BirPtuNumber", settings.BirPtuNumber.Trim()),
            ("BirPtuDateIssued", settings.BirPtuDateIssued.Trim()),
            ("BirMachineSerial", settings.BirMachineSerial.Trim()),
            ("BirAccreditationNumber", settings.BirAccreditationNumber.Trim()),
            ("BirAccreditationDateIssued", settings.BirAccreditationDateIssued.Trim()),
            ("BirDeveloperName", settings.BirDeveloperName.Trim()),
            ("BirDeveloperAddress", settings.BirDeveloperAddress.Trim()),
            ("BirDeveloperTin", settings.BirDeveloperTin.Trim()),
            ("PrinterTransport", settings.PrinterTransport.ToString()),
            ("PrinterTarget", settings.PrinterTarget.Trim()),
            ("PrinterTcpPort", Math.Clamp(settings.PrinterTcpPort, 1, 65535).ToString(CultureInfo.InvariantCulture)),
            ("PrinterSerialBaud", Math.Clamp(settings.PrinterSerialBaud, 1200, 115200).ToString(CultureInfo.InvariantCulture)),
            ("PrinterPaperWidthChars", Math.Clamp(settings.PrinterPaperWidthChars, 32, 80).ToString(CultureInfo.InvariantCulture)),
            ("OpenCashDrawerOnPrint", settings.OpenCashDrawerOnPrint ? "1" : "0"),
            ("ServerPort", Math.Clamp(settings.ServerPort, 1024, 65535).ToString(CultureInfo.InvariantCulture)),
            ("ShortcutKeyMapJson", shortcutsJson)
        ];

        foreach (var (key, value) in entries)
        {
            await SetValueAsync(connection, transaction, key, value, now, cancellationToken).ConfigureAwait(false);
        }

        var changes = new List<string>();
        if (previous.BirPosModeEnabled != settings.BirPosModeEnabled)
        {
            changes.Add($"BirPosModeEnabled: {previous.BirPosModeEnabled} -> {settings.BirPosModeEnabled}");
        }

        if (previous.PrinterTransport != settings.PrinterTransport || previous.PrinterTarget != settings.PrinterTarget.Trim())
        {
            changes.Add($"Printer: {previous.PrinterTransport}({previous.PrinterTarget}) -> {settings.PrinterTransport}({settings.PrinterTarget.Trim()})");
        }

        if (!string.Equals(previousShortcutsJson, shortcutsJson, StringComparison.Ordinal))
        {
            changes.Add("ShortcutKeyMap updated");
        }

        var detail = changes.Count > 0
            ? $"Updated settings: {string.Join("; ", changes)}."
            : "Updated store/configuration settings.";
        await AuthService.WriteAuditAsync(connection, transaction, actorUserId, "SETTINGS_UPDATE", detail, now, cancellationToken)
            .ConfigureAwait(false);

        var updated = await LoadAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return updated;
    }

    internal static async Task SetValueAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string key,
        string value,
        string now,
        CancellationToken cancellationToken)
    {
        await using var upsert = connection.CreateCommand();
        upsert.Transaction = transaction;
        upsert.CommandText = """
            INSERT INTO AppSettings (Key, Value, UpdatedAt)
            VALUES ($key, $value, $updatedAt)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value, UpdatedAt = excluded.UpdatedAt;
            """;
        upsert.Parameters.AddWithValue("$key", key);
        upsert.Parameters.AddWithValue("$value", value);
        upsert.Parameters.AddWithValue("$updatedAt", now);
        await upsert.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }
}
