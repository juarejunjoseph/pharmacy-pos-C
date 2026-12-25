using System.Threading;

namespace POS.ServerApp;

internal static class Program
{
    private const string MutexName = "Global\\PharmacyPOS_ControlServer_SingleInstance";

    [STAThread]
    private static void Main()
    {
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show(
                "PharmacyPOS Control Server is already running. Check the Windows system tray.",
                "PharmacyPOS Control Server",
                MessageBoxButtons.OK,
                MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Application.Run(new ServerMainForm());
    }
}
