using VT3CyberZone.Client.Api;
using VT3CyberZone.Client.Security;
using VT3CyberZone.Shared.Lan;

namespace VT3CyberZone.Client.Forms;

/// <summary>
/// Hộp thoại kỹ thuật viên (Ctrl + Shift + Q) yêu cầu tài khoản ADMIN/STAFF để tắt phần mềm khóa máy hoặc cấu hình lại địa chỉ Server.
/// </summary>
internal sealed class AdminExitDialog : Form
{
    private readonly TextBox _txtServerUrl = new();
    private readonly TextBox _txtMachineCode = new();
    private readonly TextBox _txtAdminUser = new();
    private readonly TextBox _txtAdminPass = new() { UseSystemPasswordChar = true };
    private readonly Label _lblError = new();
    private readonly Button _btnSaveConfig = new();
    private readonly Button _btnExitApp = new();

    public AdminExitDialog()
    {
        Text = "Kỹ thuật viên / Quản trị máy trạm";
        ClientSize = new Size(410, 392);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        TopMost = true;
        BackColor = Color.FromArgb(16, 28, 52);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        _txtServerUrl.Text = ClientApiService.Instance.ServerUrl;
        _txtMachineCode.Text = ClientApiService.Instance.MachineCode;

        AddField("Địa chỉ Server", _txtServerUrl, 16);
        _txtServerUrl.Width = 250;
        var btnAutoFind = new Button
        {
            Text = "🔍 Tự tìm Wi-Fi",
            Bounds = new Rectangle(276, 38, 114, 28),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(30, 95, 180),
            ForeColor = Color.White,
            Font = new Font("Segoe UI", 8.5f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnAutoFind.FlatAppearance.BorderSize = 0;
        btnAutoFind.Click += async (_, _) =>
        {
            btnAutoFind.Enabled = false;
            _lblError.ForeColor = Color.FromArgb(145, 200, 255);
            _lblError.Text = "📡 Đang dò tìm Server trong Wi-Fi...";
            try
            {
                var found = await LanServerManager.DiscoverLanServerAsync();
                if (found is not null)
                {
                    var url = found.IsLocalMachine ? "http://127.0.0.1:5121" : found.ServerUrl;
                    _txtServerUrl.Text = url;
                    ClientApiService.Instance.SetServerAddress(url, persistToFile: true);
                    AntiCheatGuard.UpdateActiveSessionInGuardState();
                    _lblError.ForeColor = Color.FromArgb(120, 235, 165);
                    _lblError.Text = $"Đã tìm thấy Server: {found.ServerUrl} ({found.HostName})";
                }
                else
                {
                    _lblError.ForeColor = Color.FromArgb(255, 175, 110);
                    _lblError.Text = "Không tìm thấy Server nào đang chạy trong Wi-Fi.";
                }
            }
            finally
            {
                btnAutoFind.Enabled = true;
            }
        };
        Controls.Add(btnAutoFind);
        AddField("Mã máy trạm", _txtMachineCode, 74);
        AddField("Tài khoản Quản trị / Thu ngân (để thoát khóa máy)", _txtAdminUser, 140);
        AddField("Mật khẩu Quản trị", _txtAdminPass, 198);

        _lblError.Bounds = new Rectangle(20, 254, 370, 22);
        _lblError.ForeColor = Color.FromArgb(255, 130, 135);
        _lblError.Font = new Font("Segoe UI", 9f);
        Controls.Add(_lblError);

        var btnClose = new Button
        {
            Text = "Đóng",
            Bounds = new Rectangle(20, 286, 85, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(40, 56, 84),
            ForeColor = Color.White,
            DialogResult = DialogResult.Cancel
        };
        btnClose.FlatAppearance.BorderSize = 0;

        _btnSaveConfig.Text = "Lưu cấu hình";
        _btnSaveConfig.Bounds = new Rectangle(115, 286, 118, 36);
        _btnSaveConfig.FlatStyle = FlatStyle.Flat;
        _btnSaveConfig.BackColor = Color.FromArgb(23, 136, 255);
        _btnSaveConfig.ForeColor = Color.White;
        _btnSaveConfig.FlatAppearance.BorderSize = 0;
        _btnSaveConfig.Click += BtnSaveConfig_Click;

        _btnExitApp.Text = "Thoát khóa máy";
        _btnExitApp.Bounds = new Rectangle(243, 286, 147, 36);
        _btnExitApp.FlatStyle = FlatStyle.Flat;
        _btnExitApp.BackColor = Color.FromArgb(198, 45, 58);
        _btnExitApp.ForeColor = Color.White;
        _btnExitApp.FlatAppearance.BorderSize = 0;
        _btnExitApp.Click += BtnExitApp_Click;

        var btnHostLocal = new Button
        {
            Text = "🚀 Tự khởi tạo Server trên máy này (Cấu hình MySQL)",
            Bounds = new Rectangle(20, 338, 370, 36),
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(20, 128, 86),
            ForeColor = Color.White,
            Font = new Font("Segoe UI Semibold", 9f, FontStyle.Bold),
            Cursor = Cursors.Hand
        };
        btnHostLocal.FlatAppearance.BorderSize = 0;
        btnHostLocal.Click += async (_, _) =>
        {
            var cfg = HostSetupDialog.ShowPrompt(this, LanServerManager.LoadStoredConfig(), null);
            if (cfg is null) return;

            btnHostLocal.Enabled = false;
            _lblError.ForeColor = Color.FromArgb(145, 200, 255);
            _lblError.Text = "🚀 Đang khởi tạo Server trên máy này...";
            try
            {
                LanServerManager.SaveStoredConfig(cfg);
                LanServerManager.StopManagedServer();
                var res = await Task.Run(() => LanServerManager.EnsureServerConnectedAsync(
                    configuredUrl: "http://127.0.0.1:5121",
                    allowAutoHost: true,
                    promptForMySqlConfig: null,
                    onStatus: null));

                if (res.Connected)
                {
                    _txtServerUrl.Text = res.ServerUrl;
                    ClientApiService.Instance.SetServerAddress(res.ServerUrl, persistToFile: true);
                    AntiCheatGuard.UpdateActiveSessionInGuardState();
                    _lblError.ForeColor = Color.FromArgb(120, 235, 165);
                    _lblError.Text = res.StatusMessage;
                }
                else
                {
                    _lblError.ForeColor = Color.FromArgb(255, 130, 135);
                    _lblError.Text = res.StatusMessage;
                }
            }
            finally
            {
                btnHostLocal.Enabled = true;
            }
        };

        Controls.AddRange([btnClose, _btnSaveConfig, _btnExitApp, btnHostLocal]);
        CancelButton = btnClose;
    }

    private void AddField(string label, TextBox box, int top)
    {
        Controls.Add(new Label
        {
            Text = label,
            Bounds = new Rectangle(20, top, 370, 20),
            ForeColor = Color.FromArgb(190, 210, 240)
        });
        box.Bounds = new Rectangle(20, top + 22, 370, 28);
        box.BackColor = Color.FromArgb(9, 17, 34);
        box.ForeColor = Color.White;
        box.BorderStyle = BorderStyle.FixedSingle;
        Controls.Add(box);
    }

    private void BtnSaveConfig_Click(object? sender, EventArgs e)
    {
        try
        {
            ClientApiService.Instance.UpdateConfig(_txtServerUrl.Text, _txtMachineCode.Text);
            _lblError.ForeColor = Color.FromArgb(120, 235, 165);
            _lblError.Text = "Đã lưu cấu hình Server & Mã máy trạm.";
        }
        catch (Exception ex)
        {
            _lblError.ForeColor = Color.FromArgb(255, 130, 135);
            _lblError.Text = ex.Message;
        }
    }

    private async void BtnExitApp_Click(object? sender, EventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_txtAdminUser.Text) || string.IsNullOrWhiteSpace(_txtAdminPass.Text))
        {
            _lblError.ForeColor = Color.FromArgb(255, 130, 135);
            _lblError.Text = "Nhập tài khoản và mật khẩu quản trị để thoát khóa máy.";
            return;
        }

        _btnExitApp.Enabled = false;
        try
        {
            ClientApiService.Instance.UpdateConfig(_txtServerUrl.Text, _txtMachineCode.Text);
            var allowed = await ClientApiService.Instance.VerifyAdminExitAsync(_txtAdminUser.Text.Trim(), _txtAdminPass.Text);
            if (allowed)
            {
                DialogResult = DialogResult.Abort;
                Close();
            }
        }
        catch (Exception ex)
        {
            _lblError.ForeColor = Color.FromArgb(255, 130, 135);
            _lblError.Text = ex.Message;
        }
        finally
        {
            if (!IsDisposed)
                _btnExitApp.Enabled = true;
        }
    }
}
