namespace POS.ServerApp;

internal sealed class FirstRunSetupForm : Form
{
    private readonly TextBox _password = new();
    private readonly TextBox _confirmPassword = new();

    public string AdminPassword => _password.Text;

    public FirstRunSetupForm()
    {
        Text = "First-time PharmacyPOS setup";
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ClientSize = new Size(440, 230);
        Font = new Font("Segoe UI", 9F);

        var message = new Label
        {
            Text = "Create the initial admin password (at least 12 characters). It is stored as a password hash.",
            AutoSize = false,
            Location = new Point(18, 18),
            Size = new Size(400, 42)
        };
        var passwordLabel = new Label
        {
            Text = "Admin password",
            AutoSize = true,
            Location = new Point(18, 76)
        };
        _password.Location = new Point(150, 72);
        _password.Size = new Size(270, 26);
        _password.UseSystemPasswordChar = true;
        _password.BorderStyle = BorderStyle.FixedSingle;

        var confirmLabel = new Label
        {
            Text = "Confirm password",
            AutoSize = true,
            Location = new Point(18, 116)
        };
        _confirmPassword.Location = new Point(150, 112);
        _confirmPassword.Size = new Size(270, 26);
        _confirmPassword.UseSystemPasswordChar = true;
        _confirmPassword.BorderStyle = BorderStyle.FixedSingle;

        var createButton = new Button
        {
            Text = "Create database",
            Location = new Point(270, 166),
            Size = new Size(150, 34),
            FlatStyle = FlatStyle.Flat,
            DialogResult = DialogResult.None
        };
        createButton.FlatAppearance.BorderSize = 1;
        createButton.Click += (_, _) => ValidateInput();

        var cancelButton = new Button
        {
            Text = "Cancel",
            Location = new Point(175, 166),
            Size = new Size(85, 34),
            FlatStyle = FlatStyle.Flat,
            DialogResult = DialogResult.Cancel
        };
        cancelButton.FlatAppearance.BorderSize = 1;

        Controls.AddRange(
        [
            message,
            passwordLabel,
            _password,
            confirmLabel,
            _confirmPassword,
            cancelButton,
            createButton
        ]);
        AcceptButton = createButton;
        CancelButton = cancelButton;
    }

    private void ValidateInput()
    {
        if (_password.Text.Length < 12)
        {
            MessageBox.Show(this, "Use at least 12 characters.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _password.Focus();
            return;
        }

        if (!string.Equals(_password.Text, _confirmPassword.Text, StringComparison.Ordinal))
        {
            MessageBox.Show(this, "The passwords do not match.", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            _confirmPassword.Focus();
            return;
        }

        DialogResult = DialogResult.OK;
        Close();
    }
}
