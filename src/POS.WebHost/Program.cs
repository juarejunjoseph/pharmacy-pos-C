using POS.WebApp;

var dataDir = Environment.GetEnvironmentVariable("PHARMACYPOS_DATA_DIR");
if (string.IsNullOrWhiteSpace(dataDir))
{
    dataDir = Path.Combine(Directory.GetCurrentDirectory(), "data");
}

var port = 5050;
if (int.TryParse(Environment.GetEnvironmentVariable("PHARMACYPOS_PORT"), out var envPort) &&
    envPort is >= 1 and <= 65535)
{
    port = envPort;
}

var seedDemo = !string.Equals(Environment.GetEnvironmentVariable("PHARMACYPOS_DEMO_SEED"), "false",
    StringComparison.OrdinalIgnoreCase);

var options = new PosServerOptions(
    DataDirectory: dataDir,
    Port: port,
    BindAllInterfaces: true,
    SeedDemoData: seedDemo);

await using var host = new PosWebHost(options);
host.LogReceived += line => Console.WriteLine(line);

var shutdown = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    shutdown.Cancel();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) =>
{
    if (!shutdown.IsCancellationRequested)
    {
        shutdown.Cancel();
    }
};

await host.StartAsync(shutdown.Token).ConfigureAwait(false);
Console.WriteLine($"PharmacyPOS WebHost running. Open {host.LocalUrl} in your browser.");
Console.WriteLine($"Data directory: {host.DataDirectory}");

try
{
    await Task.Delay(Timeout.Infinite, shutdown.Token).ConfigureAwait(false);
}
catch (OperationCanceledException)
{
    // Graceful shutdown
}

await host.StopAsync().ConfigureAwait(false);
