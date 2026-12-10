using YamlDotNet.RepresentationModel;

namespace FactoryFileRelay.Setup;

internal sealed record TaskFields(string Id, string LocalDirectory, string Remote, string DriveFolder);
internal sealed record TaskRow(TaskFields Fields, int? OriginalIndex);

internal static class TaskYamlEditor
{
    public static string FileName(bool upload) => upload ? "scan.yaml" : "receive.yaml";

    public static string DraftPath(string localAppData, bool upload) =>
        Path.Combine(localAppData, "FactoryFileRelay", "drafts", FileName(upload));

    public static TaskRow[] ReadAll(string path, bool upload)
    {
        var (_, tasks) = Load(path);
        return tasks.Select((task, index) => new TaskRow(Read(task, path, upload), index)).ToArray();
    }

    private static TaskFields Read(YamlMappingNode task, string path, bool upload)
    {
        var remotePath = Required(task, "driveFolder").Split(':', 2);
        if (remotePath.Length != 2 || !SetupRequest.IsRemoteName(remotePath[0]) ||
            !remotePath[1].Split('/').All(SetupRequest.IsFolderSegment))
            throw new ArgumentException("YAML 包含無法編輯的 Drive 目錄。");
        return new(Required(task, "taskId"),
            Resolve(Required(task, upload ? "sourceRoot" : "destinationRoot"), path), remotePath[0], remotePath[1]);
    }

    public static void SaveAll(string? source, string destination, bool upload, IReadOnlyList<TaskRow> rows)
    {
        if (rows.Count == 0)
            throw new ArgumentException("至少需要一個任務。");
        var (root, original) = source is null ? (NewDocument(upload), []) : Load(source);
        var localKey = upload ? "sourceRoot" : "destinationRoot";
        if (source is not null && !upload && root.Children.ContainsKey(new YamlScalarNode("stateDirectory")))
            Set(root, "stateDirectory", Resolve(Required(root, "stateDirectory"), source));

        var tasks = new YamlSequenceNode();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var localRoots = new List<string>();
        var driveRoots = new List<string>();
        var usedOriginals = new HashSet<int>();
        foreach (var row in rows)
        {
            var fields = row.Fields;
            Validate(fields);
            if (!ids.Add(fields.Id))
                throw new ArgumentException($"任務 ID 重複：{fields.Id}。");
            var local = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fields.LocalDirectory));
            var drive = $"{fields.Remote}:{fields.DriveFolder}";
            if (localRoots.Any(path => Overlaps(path, local, Path.DirectorySeparatorChar)) ||
                driveRoots.Any(path => Overlaps(path, drive, '/')))
                throw new ArgumentException($"任務 {fields.Id} 的本機或 Drive 目錄與其他任務重疊。");
            localRoots.Add(local);
            driveRoots.Add(drive);

            YamlMappingNode task;
            if (row.OriginalIndex is { } index)
            {
                if (index < 0 || index >= original.Length || !usedOriginals.Add(index))
                    throw new ArgumentException("原始任務與畫面不符。請重新開啟 YAML。");
                task = original[index];
                _ = Required(task, localKey);
            }
            else
            {
                task = new YamlMappingNode();
                if (!upload)
                    Set(task, "collision", "rename");
            }
            Set(task, "taskId", fields.Id);
            Set(task, localKey, local);
            Set(task, "driveFolder", drive);
            tasks.Add(task);
        }
        root.Children[new YamlScalarNode("tasks")] = tasks;
        Write(root, destination);
    }

    private static void Validate(TaskFields fields)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(fields.Id, @"\A[A-Za-z0-9_-]+\z") ||
            fields.Id.Length > 128)
            throw new ArgumentException("任務 ID 須為 1–128 個英數字、連字號或底線。");
        if (!Path.IsPathFullyQualified(fields.LocalDirectory) || !Directory.Exists(fields.LocalDirectory))
            throw new ArgumentException("請選擇已存在的本機目錄。");
        if (!SetupRequest.IsRemoteName(fields.Remote) || !fields.DriveFolder.Split('/').All(SetupRequest.IsFolderSegment))
            throw new ArgumentException("請選擇有效的 remote 和 Drive 子資料夾。");

    }

    private static bool Overlaps(string left, string right, char separator) =>
        left.Equals(right, StringComparison.OrdinalIgnoreCase) ||
        left.StartsWith(right.EndsWith(separator) ? right : right + separator, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(left.EndsWith(separator) ? left : left + separator, StringComparison.OrdinalIgnoreCase);

    private static void Write(YamlMappingNode root, string destination)
    {
        var temporary = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, $".ffr-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew))
            using (var writer = new StreamWriter(stream))
                WriteDocument(new YamlStream(new YamlDocument(root)), writer);
            File.Move(temporary, destination, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public static void WriteDocument(YamlStream document, TextWriter output)
    {
        using var buffer = new StringWriter();
        document.Save(buffer, assignAnchors: false);
        var yaml = buffer.ToString().TrimEnd('\r', '\n');
        var lastLine = yaml.LastIndexOf('\n');
        if (lastLine >= 0 && yaml.AsSpan(lastLine + 1).SequenceEqual("..."))
            yaml = yaml[..lastLine].TrimEnd('\r', '\n');
        output.WriteLine(yaml);
    }

    private static (YamlMappingNode Root, YamlMappingNode[] Tasks) Load(string path)
    {
        using var reader = File.OpenText(path);
        var document = new YamlStream();
        document.Load(reader);
        if (document.Documents.Count != 1 || document.Documents[0].RootNode is not YamlMappingNode root ||
            !root.Children.TryGetValue(new YamlScalarNode("tasks"), out var tasks) ||
            tasks is not YamlSequenceNode sequence || sequence.Children.Count == 0 ||
            sequence.Children.Any(task => task is not YamlMappingNode))
            throw new ArgumentException("YAML 須包含至少一個有效的 tasks 項目。");
        return (root, sequence.Children.Cast<YamlMappingNode>().ToArray());
    }

    private static YamlMappingNode NewDocument(bool upload)
    {
        var root = new YamlMappingNode();
        var log = new YamlMappingNode();
        Set(log, "maxBytes", "1048576");
        Set(log, "retainedFiles", "5");
        root.Add("rollingLog", log);
        if (!upload)
        {
            Set(root, "rcEndpoint", "http://127.0.0.1:5572/");
            Set(root, "stateDirectory", "./state");
            Set(root, "pollSeconds", "60");
        }
        return root;
    }

    private static string Required(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) &&
        value is YamlScalarNode { Value: { Length: > 0 } text }
            ? text
            : throw new ArgumentException($"YAML 缺少 {key}。請確認主機角色與檔案相符。");

    private static void Set(YamlMappingNode node, string key, string value) =>
        node.Children[new YamlScalarNode(key)] = new YamlScalarNode(value);

    private static string Resolve(string value, string source) =>
        Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(source))!);
}
