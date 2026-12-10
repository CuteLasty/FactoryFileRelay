namespace FactoryFileRelay.Setup;

internal sealed class DriveOAuthForm : Form
{
    private readonly TextBox clientId = new() { Dock = DockStyle.Fill };
    private readonly TextBox clientSecret = new() { Dock = DockStyle.Fill, UseSystemPasswordChar = true };
    private readonly Label status = new() { AutoSize = true };

    public string ClientId => clientId.Text.Trim();
    public string ClientSecret => clientSecret.Text.Trim();

    public DriveOAuthForm(bool upload)
    {
        Text = "Google Drive OAuth 用戶端";
        ClientSize = new(570, 225);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false;
        MaximizeBox = false;

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(14), ColumnCount = 2, RowCount = 6 };
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        var help = new Label
        {
            AutoSize = true,
            Text = "請使用已啟用 Drive API 的 Google OAuth 桌面應用程式用戶端。"
        };
        layout.Controls.Add(help, 0, 0);
        layout.SetColumnSpan(help, 2);
        layout.Controls.Add(new Label { Text = "Client ID", AutoSize = true }, 0, 1);
        layout.Controls.Add(clientId, 1, 1);
        layout.Controls.Add(new Label { Text = "Client Secret", AutoSize = true }, 0, 2);
        layout.Controls.Add(clientSecret, 1, 2);
        var access = new Label { AutoSize = true, Text = upload ? "上傳授權：讀取及寫入 Drive" : "下載授權：唯讀 Drive" };
        layout.Controls.Add(access, 0, 3);
        layout.SetColumnSpan(access, 2);
        layout.Controls.Add(status, 0, 4);
        layout.SetColumnSpan(status, 2);
        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true };
        var connect = new Button { Text = "開始授權", AutoSize = true };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([connect, cancel]);
        layout.Controls.Add(buttons, 0, 5);
        layout.SetColumnSpan(buttons, 2);
        Controls.Add(layout);
        AcceptButton = connect;
        CancelButton = cancel;

        connect.Click += (_, _) =>
        {
            if (DriveOAuthConfiguration.IsClientId(ClientId) && DriveOAuthConfiguration.IsClientSecret(ClientSecret))
                DialogResult = DialogResult.OK;
            else
                status.Text = "請輸入有效的 Google OAuth Client ID 和 Client Secret。";
        };
    }
}
