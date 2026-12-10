using System.ComponentModel;
using System.Text.Json;

namespace FactoryFileRelay.Setup;

internal sealed class DriveFolderForm : Form
{
    private readonly ListBox entries = new() { Dock = DockStyle.Fill };
    private readonly Label location = new() { AutoSize = true, MaximumSize = new(560, 0) };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(560, 0) };
    private readonly Button back = new() { Text = "上一層", AutoSize = true };
    private readonly Button open = new() { Text = "開啟", AutoSize = true };
    private readonly Button retry = new() { Text = "重新整理", AutoSize = true };
    private readonly Button select = new() { Text = "使用此資料夾", AutoSize = true };
    private readonly CancellationTokenSource lifetime = new();
    private bool loading;
    private bool confirmedListing;
    public string Folder { get; private set; } = "";

    public DriveFolderForm(string executable, string config, string remote)
    {
        Text = "選擇 Google Drive 資料夾";
        ClientSize = new(600, 380);
        MinimumSize = new(500, 300);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new(12), ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.Percent, 100));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        layout.RowStyles.Add(new(SizeType.AutoSize));
        var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.AddRange([back, open, retry, select, cancel]);
        layout.Controls.Add(location, 0, 0);
        layout.Controls.Add(entries, 0, 1);
        layout.Controls.Add(status, 0, 2);
        layout.Controls.Add(buttons, 0, 3);
        Controls.Add(layout);
        CancelButton = cancel;

        Shown += async (_, _) => await LoadAsync("");
        back.Click += async (_, _) => await LoadAsync(Folder.Contains('/') ? Folder[..Folder.LastIndexOf('/')] : "");
        retry.Click += async (_, _) => await LoadAsync(Folder);
        open.Click += async (_, _) => await OpenSelectedAsync();
        entries.DoubleClick += async (_, _) => await OpenSelectedAsync();
        entries.SelectedIndexChanged += (_, _) => UpdateButtons();
        select.Click += (_, _) => DialogResult = DialogResult.OK;
        FormClosed += (_, _) =>
        {
            lifetime.Cancel();
            lifetime.Dispose();
        };

        Task OpenSelectedAsync() => !loading && entries.SelectedItem is DriveFolderEntry { CanOpen: true } entry
            ? LoadAsync(Folder.Length == 0 ? entry.Name : $"{Folder}/{entry.Name}")
            : Task.CompletedTask;

        async Task LoadAsync(string folder)
        {
            if (loading)
                return;
            loading = true;
            confirmedListing = false;
            Folder = folder;
            location.Text = $"{remote}:{Folder}";
            status.Text = "正在讀取資料夾…";
            entries.Items.Clear();
            UpdateButtons();
            var token = lifetime.Token;
            try
            {
                var result = await DriveFolderListing.LoadAsync(executable, config, remote, Folder, token);
                if (token.IsCancellationRequested)
                    return;
                entries.Items.AddRange(result);
                confirmedListing = true;
                status.Text = result.Length == 0 ? "此位置沒有子資料夾。" : "雙擊資料夾即可進入。";
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                status.Text = "讀取逾時。請重新整理。";
            }
            catch (Exception ex) when (ex is IOException or Win32Exception or JsonException or InvalidOperationException)
            {
                if (!token.IsCancellationRequested)
                    status.Text = "無法讀取資料夾。請確認 Drive 授權及連線，再重新整理。";
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            finally
            {
                loading = false;
                if (!token.IsCancellationRequested)
                    UpdateButtons();
            }
        }
    }

    private void UpdateButtons()
    {
        back.Enabled = !loading && Folder.Length > 0;
        open.Enabled = !loading && entries.SelectedItem is DriveFolderEntry { CanOpen: true };
        retry.Enabled = !loading;
        select.Enabled = !loading && confirmedListing && Folder.Length > 0;
    }
}
