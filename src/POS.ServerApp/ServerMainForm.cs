using System.Diagnostics;
using Microsoft.Win32;
using POS.Data;
using POS.WebApp;

namespace POS.ServerApp;

internal sealed class ServerMainForm : Form
{
    private const string StartupRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "PharmacyPOSControlServer";

    private readonly string _dataDirectory;
    private readonly string _databasePath;
    private PosWebHost? _host;
    private bool _allowClose;

    private readonly Label _statusPill = new();
    private readonly Label _localUrlLabel = new();
    private readonly Label _lanUrlLabel = new();
    private readonly Label _dataPathLabel = new();
    private readonly NumericUpDown _portInput = new();
    private readonly CheckBox _lanToggle = new();
    private readonly CheckBox _autoStartCheck = new();
    private readonly Button _toggleBtn = new();
    private readonly Button _restartBtn = new();
    private readonly Button _copyLanBtn = new();
    private readonly TextBox _logBox = new();
    private readonly NotifyIcon _trayIcon = new();

    public ServerMainForm()
    {
        _dataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PharmacyPOS");
        Directory.CreateDirectory(_dataDirectory);
        _databasePath = Path.Combine(_dataDirectory, "pharmacy-pos.db");

        Text = "PharmacyPOS Control Server";
        StartPosition = FormStartPosition.CenterScreen;
        Width = 860;
        Height = 620;
        MinimumSize = new Size(760, 540);
        Font = new Font("Segoe UI", 9.5F);
        BackColor = Color.FromArgb(241, 245, 249);

        BuildUi();
        BuildTrayIcon();

        Shown += async (_, _) => await InitializeAndStartAsync();
        FormClosing += OnFormClosing;
    }

    private void BuildUi()
    {
        var header = new Panel
        {
            Dock = DockStyle.Top,
            Height = 76,
            BackColor = Color.FromArgb(17, 94, 89),
            Padding = new Padding(20, 14, 20, 12)
        };

        var title = new Label
        {
            Text = "PharmacyPOS Control Server",
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 16F, FontStyle.Bold),
            AutoSize = true,
            Location = new Point(20, 14)
        };

        var subtitle = new Label
        {
            Text = "Local LAN Web Server  •  Core Mode (Manual BIR Booklet) & Hidden BIR RMO 24-2023 Ready",
            ForeColor = Color.FromArgb(204, 251, 241),
            Font = new Font("Segoe UI", 9F),
            AutoSize = true,
            Location = new Point(22, 46)
        };

        _statusPill.Text = "STARTING...";
        _statusPill.Font = new Font("Segoe UI", 9.5F, FontStyle.Bold);
        _statusPill.ForeColor = Color.White;
        _statusPill.BackColor = Color.FromArgb(180, 83, 9);
        _statusPill.TextAlign = ContentAlignment.MiddleCenter;
        _statusPill.Size = new Size(124, 32);
        _statusPill.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _statusPill.Location = new Point(header.Width - 150, 22);

        header.Controls.AddRange([title, subtitle, _statusPill]);
        header.Resize += (_, _) => _statusPill.Location = new Point(header.Width - 150, 22);

        var body = new Panel
        {
            Dock = DockStyle.Fill,
            Padding = new Padding(18)
        };

        // Connection Info Card
        var infoCard = CreateCard(18, 14, 808, 130);
        infoCard.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

        _localUrlLabel.Text = "Local URL:  http://localhost:5050";
        _localUrlLabel.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        _localUrlLabel.Location = new Point(16, 16);
        _localUrlLabel.AutoSize = true;

        _lanUrlLabel.Text = "LAN URL (Cashier PCs):  detecting...";
        _lanUrlLabel.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
        _lanUrlLabel.ForeColor = Color.FromArgb(15, 118, 110);
        _lanUrlLabel.Location = new Point(16, 44);
        _lanUrlLabel.AutoSize = true;

        _copyLanBtn.Text = "Copy LAN URL";
        _copyLanBtn.Size = new Size(120, 28);
        _copyLanBtn.Location = new Point(668, 40);
        _copyLanBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _copyLanBtn.Click += (_, _) => CopyLanUrl();

        _dataPathLabel.Text = $"Data Folder:  {_dataDirectory}";
        _dataPathLabel.ForeColor = Color.FromArgb(71, 85, 105);
        _dataPathLabel.Location = new Point(16, 74);
        _dataPathLabel.AutoSize = true;

        var portLabel = new Label { Text = "Port:", Location = new Point(16, 100), AutoSize = true };
        _portInput.Minimum = 1024;
        _portInput.Maximum = 65535;
        _portInput.Value = 5050;
        _portInput.Location = new Point(56, 97);
        _portInput.Width = 80;

        _lanToggle.Text = "Allow LAN Connections (Cashier PCs & Queue TV)";
        _lanToggle.Checked = true;
        _lanToggle.AutoSize = true;
        _lanToggle.Location = new Point(156, 99);

        _autoStartCheck.Text = "Start with Windows";
        _autoStartCheck.AutoSize = true;
        _autoStartCheck.Location = new Point(520, 99);
        _autoStartCheck.Checked = IsAutoStartEnabled();
        _autoStartCheck.CheckedChanged += (_, _) => SetAutoStart(_autoStartCheck.Checked);

        infoCard.Controls.AddRange([_localUrlLabel, _lanUrlLabel, _copyLanBtn, _dataPathLabel, portLabel, _portInput, _lanToggle, _autoStartCheck]);

        // Controls Bar
        var actionsFlow = new FlowLayoutPanel
        {
            Location = new Point(18, 156),
            Size = new Size(808, 46),
            Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right,
            WrapContents = true
        };

        _toggleBtn.Text = "Stop Server";
        _toggleBtn.Size = new Size(116, 36);
        _toggleBtn.BackColor = Color.FromArgb(185, 28, 28);
        _toggleBtn.ForeColor = Color.White;
        _toggleBtn.FlatStyle = FlatStyle.Flat;
        _toggleBtn.Click += async (_, _) => await ToggleServerAsync();

        _restartBtn.Text = "Restart";
        _restartBtn.Size = new Size(92, 36);
        _restartBtn.Click += async (_, _) => await RestartServerAsync();

        var openPosBtn = new Button { Text = "Open POS / Admin", Size = new Size(140, 36), BackColor = Color.FromArgb(15, 118, 110), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        openPosBtn.Click += (_, _) => OpenUrl(_host?.LocalUrl ?? $"http://localhost:{_portInput.Value}");

        var openQueueBtn = new Button { Text = "Open Queue TV", Size = new Size(124, 36) };
        openQueueBtn.Click += (_, _) => OpenUrl($"{_host?.LocalUrl ?? $"http://localhost:{_portInput.Value}"}/queue");

        var backupBtn = new Button { Text = "Backup Database", Size = new Size(134, 36) };
        backupBtn.Click += async (_, _) => await BackupDatabaseAsync();

        var folderBtn = new Button { Text = "Open Data Folder", Size = new Size(134, 36) };
        folderBtn.Click += (_, _) => Process.Start(new ProcessStartInfo("explorer.exe", _dataDirectory) { UseShellExecute = true });

        actionsFlow.Controls.AddRange([_toggleBtn, _restartBtn, openPosBtn, openQueueBtn, backupBtn, folderBtn]);

        // Log Panel
        var logLabel = new Label
        {
            Text = "Live Server Log",
            Font = new Font("Segoe UI", 9.5F, FontStyle.Bold),
            ForeColor = Color.FromArgb(30, 41, 59),
            Location = new Point(18, 212),
            AutoSize = true
        };

        _logBox.Multiline = true;
        _logBox.ReadOnly = true;
        _logBox.ScrollBars = ScrollBars.Vertical;
        _logBox.Font = new Font("Consolas", 9F);
        _logBox.BackColor = Color.FromArgb(15, 23, 42);
        _logBox.ForeColor = Color.FromArgb(226, 232, 240);
        _logBox.Location = new Point(18, 236);
        _logBox.Size = new Size(808, 250);
        _logBox.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;

        body.Controls.AddRange([infoCard, actionsFlow, logLabel, _logBox]);
        Controls.Add(body);
        Controls.Add(header);
    }

    private void BuildTrayIcon()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("Show Control Server", null, (_, _) => RestoreFromTray());
        menu.Items.Add("Open POS in Browser", null, (_, _) => OpenUrl(_host?.LocalUrl ?? $"http://localhost:{_portInput.Value}"));
        menu.Items.Add("Open Queue Board", null, (_, _) => OpenUrl($"{_host?.LocalUrl ?? $"http://localhost:{_portInput.Value}"}/queue"));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Restart Server", null, async (_, _) => await RestartServerAsync());
        menu.Items.Add("Exit PharmacyPOS Server", null, (_, _) => ExitApplication());

        _trayIcon.Text = "PharmacyPOS Control Server";
        _trayIcon.Icon = SystemIcons.Application;
        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.Visible = true;
        _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
    }

    private async Task InitializeAndStartAsync()
    {
        try
        {
            var connStr = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder
            {
                DataSource = _databasePath,
                Cache = Microsoft.Data.Sqlite.SqliteCacheMode.Shared
            }.ToString();

            var wasInitialized = await DatabaseInitializer.IsInitializedAsync(connStr);
            if (!wasInitialized)
            {
                using var setupForm = new FirstRunSetupForm();
                if (setupForm.ShowDialog(this) != DialogResult.OK)
                {
                    ExitApplication();
                    return;
                }

                await DatabaseInitializer.InitializeAsync(connStr, setupForm.AdminPassword);
                var demoStock = await DemoDataSeeder.SeedIfDatabaseIsEmptyAsync(connStr);
                AppendLog(demoStock is null
                    ? "Database initialized."
                    : $"Database initialized with DEMO Paracetamol 500mg ({demoStock.Value} tablets).");
            }

            await StartServerAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"STARTUP ERROR: {ex.Message}");
            UpdateStatus(false);
        }
    }

    private async Task StartServerAsync()
    {
        var port = (int)_portInput.Value;
        var bindAll = _lanToggle.Checked;
        _host = new PosWebHost(new PosServerOptions(_dataDirectory, port, bindAll, SeedDemoData: true));
        _host.LogReceived += AppendLog;

        await _host.StartAsync();
        UpdateStatus(true);
        _localUrlLabel.Text = $"Local URL:  {_host.LocalUrl}";
        var lan = _host.LanUrls.FirstOrDefault();
        _lanUrlLabel.Text = bindAll && lan is not null
            ? $"LAN URL (Cashier PCs):  {lan}"
            : "LAN URL:  Localhost only";
    }

    private async Task StopServerAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            await _host.DisposeAsync();
            _host = null;
        }
        UpdateStatus(false);
    }

    private async Task ToggleServerAsync()
    {
        try
        {
            if (_host is { IsRunning: true })
            {
                await StopServerAsync();
            }
            else
            {
                await StartServerAsync();
            }
        }
        catch (Exception ex)
        {
            AppendLog($"ERROR: {ex.Message}");
        }
    }

    private async Task RestartServerAsync()
    {
        try
        {
            await StopServerAsync();
            await StartServerAsync();
        }
        catch (Exception ex)
        {
            AppendLog($"RESTART ERROR: {ex.Message}");
        }
    }

    private async Task BackupDatabaseAsync()
    {
        try
        {
            if (_host is not null)
            {
                var path = await _host.BackupNowAsync();
                MessageBox.Show(this, $"Backup created successfully:\n{path}", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            else
            {
                var dest = Path.Combine(_dataDirectory, "backups", $"pharmacy-pos-backup-{DateTime.Now:yyyyMMdd-HHmmss}.db");
                var connStr = new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = _databasePath }.ToString();
                await DatabaseInitializer.BackupDatabaseAsync(connStr, dest);
                AppendLog($"Database backed up to {dest}");
                MessageBox.Show(this, $"Backup created successfully:\n{dest}", Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Backup failed: {ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private void UpdateStatus(bool running)
    {
        if (InvokeRequired)
        {
            BeginInvoke(() => UpdateStatus(running));
            return;
        }

        _statusPill.Text = running ? "RUNNING" : "STOPPED";
        _statusPill.BackColor = running ? Color.FromArgb(21, 128, 61) : Color.FromArgb(185, 28, 28);
        _toggleBtn.Text = running ? "Stop Server" : "Start Server";
        _toggleBtn.BackColor = running ? Color.FromArgb(185, 28, 28) : Color.FromArgb(21, 128, 61);
        _portInput.Enabled = !running;
        _lanToggle.Enabled = !running;
    }

    private void AppendLog(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            BeginInvoke(() => AppendLog(line));
            return;
        }

        _logBox.AppendText(line + Environment.NewLine);
    }

    private void CopyLanUrl()
    {
        var url = _host?.LanUrls.FirstOrDefault() ?? _host?.LocalUrl ?? $"http://localhost:{_portInput.Value}";
        Clipboard.SetText(url);
        AppendLog($"Copied URL to clipboard: {url}");
    }

    private static void OpenUrl(string url)
    {
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        if (!_allowClose && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            _trayIcon.ShowBalloonTip(2000, "PharmacyPOS Control Server",
                "Still running in the background. Right-click the tray icon to Exit.", ToolTipIcon.Info);
            return;
        }

        _trayIcon.Visible = false;
        if (_host is not null)
        {
            try
            {
                _host.StopAsync().GetAwaiter().GetResult();
                _host.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            catch
            {
                // Ignore shutdown errors on exit
            }
        }
    }

    private void ExitApplication()
    {
        _allowClose = true;
        Close();
        Application.Exit();
    }

    private static bool IsAutoStartEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, false);
        return key?.GetValue(StartupValueName) is not null;
    }

    private void SetAutoStart(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(StartupRegistryKey, true);
            if (key is null) return;
            if (enabled)
            {
                key.SetValue(StartupValueName, $"\"{Application.ExecutablePath}\"");
            }
            else
            {
                key.DeleteValue(StartupValueName, false);
            }
        }
        catch (Exception ex)
        {
            AppendLog($"Auto-start setting error: {ex.Message}");
        }
    }

    private static Panel CreateCard(int x, int y, int width, int height) => new()
    {
        Location = new Point(x, y),
        Size = new Size(width, height),
        BackColor = Color.White,
        BorderStyle = BorderStyle.FixedSingle
    };
}
