using System.ComponentModel;
using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;

namespace FactoryFileRelay.Setup;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new SetupForm());
    }
}

internal sealed class SetupForm : Form
{
    private readonly ComboBox role = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly TextBox localDirectory = new();
    private readonly TextBox remote = new() { Text = "factory-drive" };
    private readonly TextBox driveFolder = new();
    private readonly TextBox taskId = new() { Text = "relay" };
    private readonly ComboBox taskList = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    private readonly List<TaskRow> tasks = [];
    private int currentTask = -1;
    private bool loadingTaskList;
    private readonly TextBox rcloneConfig = new() { ReadOnly = true };
    private readonly TextBox taskConfiguration = new() { ReadOnly = true };
    private readonly Label localLabel = new() { AutoSize = true };
    private readonly Label status = new() { AutoSize = true, MaximumSize = new(610, 0) };
    private readonly TableLayoutPanel layout = new() { Dock = DockStyle.Fill, AutoScroll = true, ColumnCount = 3, Padding = new(16) };
    private readonly string installRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".."));
    private string? temporaryDirectory;
    private string? taskSource;

    public SetupForm()
    {
        Text = "FactoryFileRelay 設定";
        ClientSize = new(740, 460);
        MinimumSize = new(660, 430);
        StartPosition = FormStartPosition.CenterScreen;
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        layout.ColumnStyles.Add(new(SizeType.Percent, 100));
        layout.ColumnStyles.Add(new(SizeType.AutoSize));
        Controls.Add(layout);
        var feedback = new Panel { Dock = DockStyle.Bottom, Height = 65, Padding = new(16, 6, 16, 6) };
        status.Dock = DockStyle.Fill;
        status.AutoSize = false;
        status.MaximumSize = Size.Empty;
        feedback.Controls.Add(status);
        Controls.Add(feedback);
        role.Items.AddRange(["上傳", "下載"]);
        role.SelectedIndexChanged += (_, _) =>
        {
            localLabel.Text = IsUpload ? "本機來源目錄" : "本機接收目錄";
            taskSource = null;
            taskConfiguration.Clear();
            tasks.Clear();
            tasks.Add(new(new("relay", "", remote.Text.Trim(), ""), null));
            RefreshTasks(0);
        };
        role.SelectedIndex = 0;
        AddRow(new Label { Text = "主機角色", AutoSize = true }, role);
        var taskActions = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        taskActions.Controls.Add(Button("新增", (_, _) => AddTask()));
        taskActions.Controls.Add(Button("刪除", (_, _) => RemoveTask()));
        AddRow(new Label { Text = "任務清單", AutoSize = true }, taskList, taskActions);
        taskList.SelectedIndexChanged += (_, _) => SwitchTask();
        AddRow(new Label { Text = "任務 ID", AutoSize = true }, taskId);
        AddRow(localLabel, localDirectory, Button("瀏覽", (_, _) =>
        {
            using var dialog = new FolderBrowserDialog();
            if (dialog.ShowDialog(this) == DialogResult.OK)
                localDirectory.Text = dialog.SelectedPath;
        }));
        AddRow(new Label { Text = "rclone remote", AutoSize = true }, remote);
        AddRow(new Label { Text = "Drive 目錄", AutoSize = true }, driveFolder,
            Button("選擇資料夾…", (_, _) => ChooseDriveFolder()));
        AddRow(new Label { Text = "Drive 設定", AutoSize = true }, rcloneConfig,
            Button("匯入設定", (_, _) => ChooseFile(rcloneConfig, "rclone 設定|*.conf|所有檔案|*.*")));
        AddRow(new Label { Text = "整份 YAML 匯入（選用）", AutoSize = true }, taskConfiguration,
            Button("匯入 YAML", (_, _) =>
            {
                ChooseFile(taskConfiguration, "YAML|*.yaml;*.yml");
                if (taskConfiguration.TextLength > 0)
                    taskSource = null;
            }));
        var actions = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        actions.Controls.Add(Button("連接 Google Drive", async (_, _) => await ConnectAsync()));
        actions.Controls.Add(Button("開啟任務 YAML", (_, _) => OpenTask()));
        actions.Controls.Add(Button("儲存任務 YAML", (_, _) => SaveTask()));
        actions.Controls.Add(Button("套用並啟動服務", async (_, _) => await ApplyAsync()));
        layout.Controls.Add(actions, 0, layout.RowCount++);
        layout.SetColumnSpan(actions, 3);
        status.Text = "可新增或編輯多個任務，再儲存整份 YAML。整份 YAML 匯入會取代畫面上的任務清單。";
        FormClosing += (_, args) => args.Cancel = !layout.Enabled;
        FormClosed += (_, _) => CleanTemporaryDirectory();
    }

    private bool IsUpload => role.SelectedIndex == 0;

    private string TaskDraftPath => TaskYamlEditor.DraftPath(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), IsUpload);

    private void Report(string message, MessageBoxIcon icon)
    {
        status.Text = message;
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, icon);
    }

    private TaskFields ReadTaskFields() => new(taskId.Text.Trim(), localDirectory.Text.Trim(),
        remote.Text.Trim(), driveFolder.Text.Trim());

    private void CaptureTask()
    {
        if (currentTask >= 0 && currentTask < tasks.Count)
            tasks[currentTask] = tasks[currentTask] with { Fields = ReadTaskFields() };
    }

    private void RefreshTasks(int index)
    {
        loadingTaskList = true;
        try
        {
            currentTask = index;
            taskList.Items.Clear();
            for (var i = 0; i < tasks.Count; i++)
                taskList.Items.Add($"{i + 1}. {tasks[i].Fields.Id}");
            taskList.SelectedIndex = index;
        }
        finally { loadingTaskList = false; }
        var task = tasks[index].Fields;
        taskId.Text = task.Id;
        localDirectory.Text = task.LocalDirectory;
        remote.Text = task.Remote;
        driveFolder.Text = task.DriveFolder;
    }

    private void SwitchTask()
    {
        if (loadingTaskList || taskList.SelectedIndex < 0)
            return;
        var index = taskList.SelectedIndex;
        CaptureTask();
        RefreshTasks(index);
    }

    private void AddTask()
    {
        if (taskConfiguration.TextLength > 0)
        {
            status.Text = "請先用「開啟任務 YAML」載入要編輯的設定。";
            return;
        }
        CaptureTask();
        var number = tasks.Count + 1;
        while (tasks.Any(row => row.Fields.Id.Equals($"relay-{number}", StringComparison.OrdinalIgnoreCase)))
            number++;
        tasks.Add(new(new($"relay-{number}", "", remote.Text.Trim(), ""), null));
        RefreshTasks(tasks.Count - 1);
    }

    private void RemoveTask()
    {
        if (taskConfiguration.TextLength > 0 || tasks.Count == 1)
        {
            status.Text = "任務清單至少需要保留一個可編輯任務。";
            return;
        }
        if (MessageBox.Show(this, $"要從設定移除任務「{taskId.Text}」嗎？", Text, MessageBoxButtons.YesNo,
                MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            return;
        tasks.RemoveAt(currentTask);
        RefreshTasks(Math.Min(currentTask, tasks.Count - 1));
    }

    private void OpenTask()
    {
        using var dialog = new OpenFileDialog { Filter = "YAML|*.yaml;*.yml" };
        if (File.Exists(TaskDraftPath))
        {
            dialog.InitialDirectory = Path.GetDirectoryName(TaskDraftPath);
            dialog.FileName = Path.GetFileName(TaskDraftPath);
        }
        if (dialog.ShowDialog(this) != DialogResult.OK)
            return;
        try
        {
            var loaded = TaskYamlEditor.ReadAll(dialog.FileName, IsUpload);
            tasks.Clear();
            tasks.AddRange(loaded);
            RefreshTasks(0);
            taskConfiguration.Clear();
            taskSource = dialog.FileName;
            status.Text = $"已載入 {tasks.Count} 個任務。修改後可儲存整份 YAML。";
        }
        catch (ArgumentException ex) { status.Text = ex.Message; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        { status.Text = "無法讀取任務 YAML。"; }
    }

    private void SaveTask()
    {
        if (taskConfiguration.TextLength > 0)
        {
            Report("目前選擇整份匯入。要修改並儲存任務，請使用「開啟任務 YAML」載入該檔。", MessageBoxIcon.Warning);
            return;
        }
        try
        {
            var destination = TaskDraftPath;
            if (File.Exists(destination) && !string.Equals(taskSource, destination, StringComparison.OrdinalIgnoreCase) &&
                MessageBox.Show(this, $"要覆蓋這個角色的既有草稿嗎？\n{destination}", Text,
                    MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            CaptureTask();
            TaskYamlEditor.SaveAll(taskSource, destination, IsUpload, tasks);
            taskSource = destination;
            for (var i = 0; i < tasks.Count; i++)
                tasks[i] = tasks[i] with { OriginalIndex = i };
            RefreshTasks(currentTask);
            Report($"已儲存 {tasks.Count} 個任務。\n{destination}\n服務設定尚未變更。", MessageBoxIcon.Information);
        }
        catch (ArgumentException ex) { Report(ex.Message, MessageBoxIcon.Warning); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        { Report("無法儲存任務 YAML。請確認本機使用者的設定目錄可寫入。", MessageBoxIcon.Error); }
    }

    private void AddRow(Label label, Control input, Control? action = null)
    {
        var row = layout.RowCount++;
        input.Dock = DockStyle.Fill;
        layout.Controls.Add(label, 0, row);
        layout.Controls.Add(input, 1, row);
        if (action is not null)
            layout.Controls.Add(action, 2, row);
    }

    private static Button Button(string title, EventHandler handler)
    {
        var button = new Button { AutoSize = true, Text = title };
        button.Click += handler;
        return button;
    }

    private void ChooseFile(TextBox field, string filter)
    {
        using var dialog = new OpenFileDialog { Filter = filter };
        if (dialog.ShowDialog(this) == DialogResult.OK)
            field.Text = dialog.FileName;
    }

    private void ChooseDriveFolder()
    {
        var name = remote.Text.Trim();
        if (!SetupRequest.IsRemoteName(name) || !File.Exists(rcloneConfig.Text))
        {
            status.Text = "請先完成 Google Drive 授權或匯入設定，並輸入有效的 remote 名稱。";
            return;
        }

        using var dialog = new DriveFolderForm(Path.Combine(installRoot, "rclone", "rclone.exe"), rcloneConfig.Text, name);
        if (dialog.ShowDialog(this) == DialogResult.OK)
            driveFolder.Text = dialog.Folder;
    }

    private string GetTemporaryDirectory()
    {
        if (temporaryDirectory is not null)
            return temporaryDirectory;

        using var identity = WindowsIdentity.GetCurrent();
        var security = new DirectorySecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        foreach (var sid in new[] { identity.User!, new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
        {
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None,
                AccessControlType.Allow));
        }
        var directory = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"ffr-setup-{Guid.NewGuid():N}"));
        directory.Create(security);
        return temporaryDirectory = directory.FullName;
    }

    private async Task ConnectAsync()
    {
        var name = remote.Text.Trim();
        if (!SetupRequest.IsRemoteName(name))
        {
            status.Text = "remote 名稱只能使用英數字、連字號與底線。";
            return;
        }

        string settings;
        using (var dialog = new DriveOAuthForm(IsUpload))
        {
            if (dialog.ShowDialog(this) != DialogResult.OK)
                return;
            settings = DriveOAuthConfiguration.Create(name, dialog.ClientId, dialog.ClientSecret, IsUpload);
        }

        await RunAsync("請在 rclone 視窗完成授權，並以指定帳號登入 Google。", async () =>
        {
            var candidate = Path.Combine(GetTemporaryDirectory(), $"{Guid.NewGuid():N}.conf");
            var authorized = false;
            try
            {
                await File.WriteAllTextAsync(candidate, settings);
                var command = new ProcessStartInfo(Path.Combine(installRoot, "rclone", "rclone.exe")) { UseShellExecute = true };
                foreach (var argument in new[] { "config", "reconnect", $"{name}:", "--config", candidate })
                    command.ArgumentList.Add(argument);
                using var process = Process.Start(command) ?? throw new InvalidOperationException();
                await process.WaitForExitAsync();
                if (process.ExitCode != 0 || !File.Exists(candidate) ||
                    !DriveOAuthConfiguration.HasRefreshToken(File.ReadLines(candidate), name))
                    return "Google Drive 授權未完成，或未取得可續期的權杖。可重試或匯入設定。";
                rcloneConfig.Text = candidate;
                authorized = true;
                return "設定已取得。請選擇 Drive 目錄，再套用服務設定。";
            }
            finally
            {
                if (!authorized)
                    File.Delete(candidate);
            }
        });
    }

    private async Task ApplyAsync()
    {
        SetupRequest request;
        try
        {
            request = SetupRequest.Create(IsUpload, localDirectory.Text.Trim(), remote.Text.Trim(),
                driveFolder.Text, rcloneConfig.Text, taskConfiguration.Text.Trim());
        }
        catch (ArgumentException ex)
        {
            Report(ex.Message, MessageBoxIcon.Warning);
            return;
        }

        var applied = false;
        await RunAsync("正在套用設定。請確認 Windows 管理員權限提示。", async () =>
        {
            try
            {
                var imported = request.TaskConfiguration;
                if (imported is null)
                {
                    imported = Path.Combine(GetTemporaryDirectory(), TaskYamlEditor.FileName(IsUpload));
                    CaptureTask();
                    TaskYamlEditor.SaveAll(taskSource, imported, IsUpload, tasks);
                }
                var normalized = Path.Combine(GetTemporaryDirectory(), "imported.yaml");
                TaskConfigurationImport.Write(imported, normalized, IsUpload);
                request = request with { TaskConfiguration = normalized };
            }
            catch (ArgumentException ex) { return ex.Message; }
            catch (YamlDotNet.Core.YamlException) { return "任務檔案不是有效的 YAML。"; }
            var requestFile = Path.Combine(GetTemporaryDirectory(), "request.json");
            await File.WriteAllTextAsync(requestFile, JsonSerializer.Serialize(request));
            var powerShell = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
            var command = new ProcessStartInfo(powerShell)
            {
                UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(installRoot, "Apply-RelaySetup.ps1"), "-RequestPath", requestFile })
                command.ArgumentList.Add(argument);
            using var process = Process.Start(command) ?? throw new InvalidOperationException();
            await process.WaitForExitAsync();
            applied = process.ExitCode == 0;
            return process.ExitCode switch
            {
                0 => "設定完成。兩個服務已啟動，並設定為隨 Windows 開機啟動。",
                10 => "偵測到既有 FactoryFileRelay 或 rclone 服務。此按鈕用於全新註冊，既有服務與設定未變更。",
                11 => "設定未通過檢查。請確認本機目錄、rclone 設定及 YAML。",
                12 => "無法註冊或啟動服務。請檢查 Windows 服務、權限及本機 RC 連接埠。",
                13 => "rclone RC 未就緒。請檢查 rclone 服務、127.0.0.1:5572 及本機 RC 驗證。",
                14 => "另一個設定程序正在套用。請等它完成後重試。",
                15 => "SYSTEM 無法初始化或寫入 SQLite 狀態或日誌，或有另一個工作程序正在執行。",
                16 => "SYSTEM 角色預檢無法完成。請檢查任務 YAML 的欄位、角色與路徑。",
                17 => "SYSTEM 排程工作未完成。請檢查 Windows 工作排程器是否啟用。",
                18 => "SYSTEM 無法讀取或寫入任務的本機目錄。請確認資料夾存在，且 SYSTEM 有所需權限。",
                19 => "SYSTEM 連線的 rclone 無法列出 Drive 目錄。請確認匯入的授權、remote 和目錄。",
                _ => $"套用未完成（代碼 {process.ExitCode}）。請檢查 Windows 服務狀態後重試。"
            };
        });
        Report(status.Text, applied ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private async Task RunAsync(string message, Func<Task<string>> action)
    {
        layout.Enabled = false;
        status.Text = message;
        try { status.Text = await action(); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { status.Text = "已取消操作。"; }
        catch (Exception ex) when (ex is Win32Exception or IOException or UnauthorizedAccessException or InvalidOperationException)
        { status.Text = "無法開啟設定工具或寫入設定。請確認使用完整的安裝套件。"; }
        finally { layout.Enabled = true; }
    }

    private void CleanTemporaryDirectory()
    {
        if (temporaryDirectory is null)
            return;
        try { Directory.Delete(temporaryDirectory, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
