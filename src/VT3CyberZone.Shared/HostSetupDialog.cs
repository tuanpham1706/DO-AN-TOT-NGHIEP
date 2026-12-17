namespace VT3CyberZone.Shared.Lan;

/// <summary>
/// Hộp thoại cấu hình MySQL 1 lần duy nhất khi máy đầu tiên trong Wi-Fi tự khởi tạo Server.
/// Các lần mở ứng dụng sau sẽ tự động khởi chạy Server mà không hỏi lại.
/// </summary>
internal sealed class HostSetupDialog : Form
{
    private readonly TextBox _txtHost = new();
    private readonly TextBox _txtPort = new();
    private readonly TextBox _txtDatabase = new();
    private readonly TextBox _txtUser = new();
    private readonly TextBox _txtPassword = new() { UseSystemPasswordChar = true };
    private readonly Label _lblError = new();

    public HostMySqlConfig? ResultConfig { get; private set; }

    public HostSetupDialog(HostMySqlConfig? existing = null, string? errorMessage = null)
    {
        Text = "Khởi tạo Server Wi-Fi — V-T3 CyberZone";
        ClientSize = new Size(440, 390);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterScreen;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        BackColor = Color.FromArgb(14, 26, 52);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        var lblHeader = new Label
        {
            Text = "Chưa tìm thấy Server trong Wi-Fi hiện tại.\nNhập mật khẩu MySQL 1 lần để máy này tự khởi tạo Server (các máy mở sau sẽ tự động vào).",
            Bounds = new Rectangle(20, 14, 400, 46),
            ForeColor = Color.FromArgb(160, 205, 255),
            Font = new Font("Segoe UI", 9f)
        };
        Controls.Add(lblHeader);

        _txtHost.Text = existing?.Host ?? "127.0.0.1";
        _txtPort.Text = (existing?.Port ?? 3306).ToString();
        _txtDatabase.Text = existing?.Database ?? "vt3_cyberzone_db";
        _txtUser.Text = existing?.User ?? "root";
        _txtPassword.Text = existing?.Password ?? string.Empty;

        AddField("MySQL Host", _txtHost, 68, 260, 20);
        AddField("Cổng", _txtPort, 68, 125, 295);
        AddField("Tên Database", _txtDatabase, 126, 200, 20);
        AddField("Tài khoản MySQL", _txtUser, 126, 185, 235);
        AddField("Mật khẩu MySQL (lưu mã hóa cục bộ trên máy này)", _txtPassword, 184, 400, 20);

        _lblError.Bounds = new Rectangle(20, 246, 400, 44);
        _lblError.ForeColor = Color.FromArgb(255, 135, 135);
        _lblError.Font = new Font("Segoe UI", 8.8f);
        _lblError.Text = errorMessage ?? string.Empty;
        Controls.Add(_lblError);

        var lblHint = new Label
        {
            Text = "Nếu máy này không cài MySQL, bấm \"Chỉ chờ Server khác\" để tự kết nối khi máy chủ mở.",
            Bounds = new Rectangle(20, 294, 400, 32),
            ForeColor = Color.FromArgb(150, 175, 210),
            Font = new Font("Segoe UI", 8.2f)
        };
        Controls.Add(lblHint);

        var btnSkip = new Button
        {
            Text = "Chỉ chờ Server khác",
            Bounds = new Rectangle(20, 336, 170, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(42, 58, 86),
            ForeColor = Color.White,
            Cursor = Cursors.Hand,
            DialogResult = DialogResult.Cancel
        };
        btnSkip.FlatAppearance.BorderSize = 0;

        var btnStart = new Button
        {
            Text = "🚀 Khởi tạo Server & Lưu",
            Bounds = new Rectangle(202, 336, 218, 38),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(0, 122, 224),
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 9.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnStart.FlatAppearance.BorderSize = 0;
        btnStart.Click += BtnStart_Click;

        Controls.AddRange([btnSkip, btnStart]);
        AcceptButton = btnStart;
        CancelButton = btnSkip;
        Shown += (_, _) => _txtPassword.Focus();
    }

    private void AddField(string label, TextBox box, int top, int width, int left)
    {
        Controls.Add(new Label
        {
            Text = label,
            Bounds = new Rectangle(left, top, width, 20),
            ForeColor = Color.FromArgb(200, 218, 245),
            Font = new Font("Segoe UI", 8.8f)
        });

        box.Bounds = new Rectangle(left, top + 22, width, 28);
        box.BackColor = Color.FromArgb(9, 17, 34);
        box.ForeColor = Color.White;
        box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(box);
    }

    private void BtnStart_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_txtHost.Text)
            || string.IsNullOrWhiteSpace(_txtDatabase.Text)
            || string.IsNullOrWhiteSpace(_txtUser.Text))
        {
            _lblError.Text = "Vui lòng nhập đầy đủ Host, Database và Tài khoản MySQL.";
            return;
        }

        if (!int.TryParse(_txtPort.Text.Trim(), out int port) || port is < 1 or > 65535)
        {
            _lblError.Text = "Cổng MySQL không hợp lệ (mặc định 3306).";
            return;
        }

        ResultConfig = new HostMySqlConfig(
            Host: _txtHost.Text.Trim(),
            Port: port,
            Database: _txtDatabase.Text.Trim(),
            User: _txtUser.Text.Trim(),
            Password: _txtPassword.Text);

        DialogResult = DialogResult.OK;
        Close();
    }

    public static HostMySqlConfig? ShowPrompt(IWin32Window? owner, HostMySqlConfig? existing, string? errorMessage)
    {
        using var dialog = new HostSetupDialog(existing, errorMessage);
        var result = owner is not null ? dialog.ShowDialog(owner) : dialog.ShowDialog();
        return result == DialogResult.OK ? dialog.ResultConfig : null;
    }
}
