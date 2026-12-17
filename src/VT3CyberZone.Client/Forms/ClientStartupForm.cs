using VT3CyberZone.Client.Api;
using VT3CyberZone.Shared.Lan;

namespace VT3CyberZone.Client.Forms;

/// <summary>
/// Cửa sổ khởi động nhanh trước khi khóa màn hình Máy Khách:
/// Tự dò Server trong Wi-Fi, nếu chưa có thì tự khởi tạo Server cục bộ ngay trên máy này
/// (và hiện hộp thoại MySQL nếu là lần đầu mà không bị vướng khóa bàn phím).
/// </summary>
internal sealed class ClientStartupForm : Form
{
    private readonly Label _lblStatus;
    private readonly CancellationTokenSource _cts = new();

    public ServerConnectionResult? Result { get; private set; }

    public ClientStartupForm()
    {
        Text = "V-T3 CyberZone — Kết nối Máy Chủ Wi-Fi";
        ClientSize = new Size(440, 145);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        TopMost = true;
        BackColor = Color.FromArgb(12, 24, 48);
        ForeColor = Color.White;
        Font = new Font("Segoe UI", 9.5f);

        var lblTitle = new Label
        {
            Text = "⚡ V-T3 CYBERZONE — MÁY KHÁCH",
            Font = new Font("Segoe UI Black", 13.5f, FontStyle.Bold),
            ForeColor = Color.White,
            Bounds = new Rectangle(20, 20, 400, 30),
            TextAlign = ContentAlignment.MiddleCenter
        };

        _lblStatus = new Label
        {
            Text = "📡 Đang dò tìm Server trong cùng Wi-Fi...",
            Font = new Font("Segoe UI Semibold", 9.5f),
            ForeColor = Color.FromArgb(140, 200, 255),
            Bounds = new Rectangle(20, 62, 400, 44),
            TextAlign = ContentAlignment.MiddleCenter
        };

        var lblHint = new Label
        {
            Text = "Chưa có Server trong mạng? Máy này sẽ tự khởi tạo Server tự động.",
            Font = new Font("Segoe UI", 8.2f),
            ForeColor = Color.FromArgb(130, 155, 195),
            Bounds = new Rectangle(20, 112, 400, 20),
            TextAlign = ContentAlignment.MiddleCenter
        };

        Controls.AddRange([lblTitle, _lblStatus, lblHint]);
        Paint += (_, e) =>
        {
            using var pen = new Pen(Color.FromArgb(44, 96, 175), 1.5f);
            e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
        };
    }

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);
        try
        {
            Result = await Task.Run(() => LanServerManager.EnsureServerConnectedAsync(
                configuredUrl: ClientApiService.Instance.ServerUrl,
                allowAutoHost: true,
                promptForMySqlConfig: PromptMySqlOnUiThread,
                onStatus: UpdateStatusSafe,
                cancellationToken: _cts.Token));

            if (Result.Connected)
            {
                ClientApiService.Instance.SetServerAddress(Result.ServerUrl, persistToFile: true);
            }
        }
        catch
        {
            // Tiếp tục mở màn hình khóa và để timer dò tiếp
        }
        finally
        {
            if (!IsDisposed)
            {
                DialogResult = DialogResult.OK;
                Close();
            }
        }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _cts.Cancel();
        base.OnFormClosing(e);
    }

    private HostMySqlConfig? PromptMySqlOnUiThread(HostMySqlConfig? existing, string? errorMessage)
    {
        if (IsDisposed) return null;

        HostMySqlConfig? config = null;
        try
        {
            Invoke(() => config = HostSetupDialog.ShowPrompt(this, existing, errorMessage));
        }
        catch
        {
            return null;
        }

        return config;
    }

    private void UpdateStatusSafe(string message)
    {
        if (IsDisposed) return;

        void Apply()
        {
            if (!IsDisposed) _lblStatus.Text = message;
        }

        try
        {
            if (InvokeRequired) BeginInvoke(Apply);
            else Apply();
        }
        catch
        {
            // Ignore during shutdown
        }
    }
}
