using System.Diagnostics;

namespace POS.CashierApp;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new CashierLauncherForm());
    }
}

internal sealed class CashierLauncherForm : Form
{
    private readonly TextBox _urlBox = new();
    private readonly string _configPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "PharmacyPOS",
        "cashier-server-url.txt");

    public CashierLauncherForm()
    {
        Text = "PharmacyPOS Cashier Terminal";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        ClientSize = new Size(460, 180);
        Font = new Font("Segoe UI", 9.5F);

        var savedUrl = File.Exists(_configPath)
            ? File.ReadAllText(_configPath).Trim()
            : "http://localhost:5050";

        var label = new Label
        {
            Text = "Enter the PharmacyPOS Control Server URL (e.g. http://192.168.1.50:5050):",
            Location = new Point(20, 20),
            Size = new Size(420, 36)
        };

        _urlBox.Text = string.IsNullOrWhiteSpace(savedUrl) ? "http://localhost:5050" : savedUrl;
        _urlBox.Location = new Point(20, 64);
        _urlBox.Size = new Size(420, 28);

        var openBtn = new Button
        {
            Text = "Open Cashier POS",
            Location = new Point(280, 112),
            Size = new Size(160, 36),
            BackColor = Color.FromArgb(15, 118, 110),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat
        };
        openBtn.Click += (_, _) => Launch(_urlBox.Text);

        var queueBtn = new Button
        {
            Text = "Open Queue TV",
            Location = new Point(140, 112),
            Size = new Size(130, 36)
        };
        queueBtn.Click += (_, _) => Launch($"{_urlBox.Text.Trim().TrimEnd('/')}/queue");

        Controls.AddRange([label, _urlBox, queueBtn, openBtn]);
        AcceptButton = openBtn;
    }

    private void Launch(string url)
    {
        var trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            MessageBox.Show(this, "Enter a valid HTTP or HTTPS server URL.", Text,
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        var dir = Path.GetDirectoryName(_configPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.WriteAllText(_configPath, trimmed.TrimEnd('/'));
        Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
    }
}
