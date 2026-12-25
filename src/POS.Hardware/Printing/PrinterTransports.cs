using System.IO.Ports;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using POS.Shared;

namespace POS.Hardware.Printing;

public interface IReceiptPrinterTransport
{
    Task PrintRawAsync(byte[] data, string documentName, CancellationToken cancellationToken = default);
}

public sealed class TcpEscPosTransport(string host, int port = 9100) : IReceiptPrinterTransport
{
    public async Task PrintRawAsync(byte[] data, string documentName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        using var client = new TcpClient();
        await client.ConnectAsync(host.Trim(), port, cancellationToken).ConfigureAwait(false);
        await using var stream = client.GetStream();
        await stream.WriteAsync(data, cancellationToken).ConfigureAwait(false);
        await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
    }
}

public sealed class SerialPortTransport(string portName, int baudRate = 9600) : IReceiptPrinterTransport
{
    public Task PrintRawAsync(byte[] data, string documentName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(portName);
        cancellationToken.ThrowIfCancellationRequested();

        using var port = new SerialPort(portName.Trim(), baudRate, Parity.None, 8, StopBits.One)
        {
            WriteTimeout = 5000
        };
        port.Open();
        port.Write(data, 0, data.Length);
        return Task.CompletedTask;
    }
}

public sealed class FileDebugTransport(string spoolDirectory) : IReceiptPrinterTransport
{
    public async Task PrintRawAsync(byte[] data, string documentName, CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(spoolDirectory);
        var safeName = string.Concat(documentName.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff");
        var binPath = Path.Combine(spoolDirectory, $"{stamp}-{safeName}.bin");
        var txtPath = Path.Combine(spoolDirectory, $"{stamp}-{safeName}.txt");

        await File.WriteAllBytesAsync(binPath, data, cancellationToken).ConfigureAwait(false);
        var preview = EscPosBuilder.ExtractPrintableText(data);
        await File.WriteAllTextAsync(txtPath, preview, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
    }
}

#if WINDOWS
public sealed class WindowsSpoolerRawTransport(string printerName) : IReceiptPrinterTransport
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private sealed class DocInfoW
    {
        public string? pDocName;
        public string? pOutputFile;
        public string? pDataType;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool OpenPrinter(string pPrinterName, out nint phPrinter, nint pDefault);

    [DllImport("winspool.drv", EntryPoint = "ClosePrinter", SetLastError = true)]
    private static extern bool ClosePrinter(nint hPrinter);

    [DllImport("winspool.drv", EntryPoint = "StartDocPrinterW", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int StartDocPrinter(nint hPrinter, int level, [In] DocInfoW di);

    [DllImport("winspool.drv", EntryPoint = "EndDocPrinter", SetLastError = true)]
    private static extern bool EndDocPrinter(nint hPrinter);

    [DllImport("winspool.drv", EntryPoint = "StartPagePrinter", SetLastError = true)]
    private static extern bool StartPagePrinter(nint hPrinter);

    [DllImport("winspool.drv", EntryPoint = "EndPagePrinter", SetLastError = true)]
    private static extern bool EndPagePrinter(nint hPrinter);

    [DllImport("winspool.drv", EntryPoint = "WritePrinter", SetLastError = true)]
    private static extern bool WritePrinter(nint hPrinter, byte[] pBytes, int dwCount, out int dwWritten);

    public Task PrintRawAsync(byte[] data, string documentName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(printerName);
        cancellationToken.ThrowIfCancellationRequested();

        if (!OpenPrinter(printerName.Trim(), out var hPrinter, nint.Zero))
        {
            throw new InvalidOperationException(
                $"Failed to open Windows printer '{printerName}' (Win32 error {Marshal.GetLastWin32Error()}).");
        }

        try
        {
            var docInfo = new DocInfoW
            {
                pDocName = documentName,
                pDataType = "RAW"
            };

            if (StartDocPrinter(hPrinter, 1, docInfo) == 0)
            {
                throw new InvalidOperationException(
                    $"StartDocPrinter failed for '{printerName}' (Win32 error {Marshal.GetLastWin32Error()}).");
            }

            try
            {
                if (!StartPagePrinter(hPrinter))
                {
                    throw new InvalidOperationException(
                        $"StartPagePrinter failed for '{printerName}' (Win32 error {Marshal.GetLastWin32Error()}).");
                }

                try
                {
                    if (!WritePrinter(hPrinter, data, data.Length, out var written) || written != data.Length)
                    {
                        throw new InvalidOperationException(
                            $"WritePrinter failed for '{printerName}' (wrote {written}/{data.Length}, error {Marshal.GetLastWin32Error()}).");
                    }
                }
                finally
                {
                    EndPagePrinter(hPrinter);
                }
            }
            finally
            {
                EndDocPrinter(hPrinter);
            }
        }
        finally
        {
            ClosePrinter(hPrinter);
        }

        return Task.CompletedTask;
    }
}
#endif

public sealed class PrinterService(string defaultSpoolDirectory)
{
    public IReceiptPrinterTransport CreateTransport(AppConfigSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        return settings.PrinterTransport switch
        {
            PrinterTransportType.Disabled => throw new InvalidOperationException("Printer transport is set to Disabled."),
            PrinterTransportType.NetworkTcp => new TcpEscPosTransport(settings.PrinterTarget, settings.PrinterTcpPort),
            PrinterTransportType.SerialPort => new SerialPortTransport(settings.PrinterTarget, settings.PrinterSerialBaud),
            PrinterTransportType.FileDebug => new FileDebugTransport(
                string.IsNullOrWhiteSpace(settings.PrinterTarget) ? defaultSpoolDirectory : settings.PrinterTarget),
            PrinterTransportType.DotMatrixEscP => CreateRawOrNetworkTransport(settings),
            PrinterTransportType.WindowsSpooler => CreateWindowsSpooler(settings.PrinterTarget),
            _ => throw new NotSupportedException($"Unsupported printer transport: {settings.PrinterTransport}")
        };
    }

    public async Task TestPrintAsync(AppConfigSettings settings, CancellationToken cancellationToken = default)
    {
        var transport = CreateTransport(settings);
        var bytes = ReceiptFormatter.BuildTestSlip(settings);
        await transport.PrintRawAsync(bytes, "printer-test", cancellationToken).ConfigureAwait(false);
    }

    public async Task PrintInvoiceAsync(
        OrderDetail order,
        AppConfigSettings settings,
        bool isReprint = false,
        CancellationToken cancellationToken = default)
    {
        var bytes = settings.PrinterTransport == PrinterTransportType.DotMatrixEscP
            ? DotMatrixEscPFormatter.BuildLooseLeafInvoice(order, settings)
            : ReceiptFormatter.BuildBirSalesInvoice(order, settings, isReprint);

        var transport = CreateTransport(settings);
        await transport.PrintRawAsync(bytes, order.InvoiceNumber, cancellationToken).ConfigureAwait(false);
    }

    public async Task PrintQueueTicketAsync(
        OrderDetail order,
        AppConfigSettings settings,
        CancellationToken cancellationToken = default)
    {
        var transport = CreateTransport(settings);
        var bytes = ReceiptFormatter.BuildInternalQueueTicket(order, settings);
        await transport.PrintRawAsync(bytes, $"queue-{order.QueueNumber}", cancellationToken).ConfigureAwait(false);
    }

    public async Task PrintReadingAsync(
        ShiftReadingRecord reading,
        AppConfigSettings settings,
        CancellationToken cancellationToken = default)
    {
        var transport = CreateTransport(settings);
        var bytes = ReceiptFormatter.BuildReadingReceipt(reading, settings);
        await transport.PrintRawAsync(bytes, $"{reading.ReadingType}-{reading.Id}", cancellationToken).ConfigureAwait(false);
    }

    private IReceiptPrinterTransport CreateRawOrNetworkTransport(AppConfigSettings settings)
    {
        if (settings.PrinterTarget.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase))
        {
            var host = settings.PrinterTarget["tcp://".Length..];
            return new TcpEscPosTransport(host, settings.PrinterTcpPort);
        }

        if (settings.PrinterTarget.StartsWith("file:", StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrWhiteSpace(settings.PrinterTarget))
        {
            return new FileDebugTransport(defaultSpoolDirectory);
        }

        return CreateWindowsSpooler(settings.PrinterTarget);
    }

    private static IReceiptPrinterTransport CreateWindowsSpooler(string printerName)
    {
#if WINDOWS
        return new WindowsSpoolerRawTransport(printerName);
#else
        throw new PlatformNotSupportedException(
            $"WindowsSpoolerRawTransport ('{printerName}') is only supported on Windows. Use NetworkTcp, SerialPort, or FileDebug on macOS/Linux/Docker.");
#endif
    }
}
