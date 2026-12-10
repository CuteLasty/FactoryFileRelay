using System.Text.RegularExpressions;
using YamlDotNet.Core;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace FactoryFileRelay;

internal sealed class ScanConfiguration
{
    public List<ScanTask> Tasks { get; set; } = [];
    public TransferLogOptions? RollingLog { get; set; }

    public static ScanConfiguration Load(string path)
    {
        var config = ProjectYaml.Load<ScanConfiguration>(path);

        if (config?.Tasks is not { Count: > 0 })
            throw new InvalidDataException("At least one task is required.");
        config.RollingLog?.Validate();

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var roots = new List<string>();
        var folders = new List<string>();
        foreach (var task in config.Tasks)
        {
            if (task is null || !TaskIdentity.IsValid(task.TaskId) || !ids.Add(task.TaskId))
                throw new InvalidDataException("taskId must be unique and contain only letters, digits, _ or -.");
            if (config.RollingLog is not null && task.TaskId.Length > 128)
                throw new InvalidDataException("Logged task IDs must be at most 128 characters.");

            if (string.IsNullOrWhiteSpace(task.SourceRoot))
                throw task.Invalid("sourceRoot", "is required");

            task.SourceRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                task.SourceRoot, Path.GetDirectoryName(Path.GetFullPath(path))!));
            if (roots.Any(root => Overlaps(root, task.SourceRoot, Path.DirectorySeparatorChar,
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                throw task.Invalid("sourceRoot", "overlaps another task");
            roots.Add(task.SourceRoot);

            if (task.DriveFolder is null || !Regex.IsMatch(task.DriveFolder,
                    @"\A[A-Za-z0-9_-]+:[^:/\\\r\n]+(?:/[^:/\\\r\n]+)*\z") ||
                task.DriveFolder.Split(':')[1].Split('/').Any(segment =>
                    string.IsNullOrWhiteSpace(segment) || segment is "." or ".."))
                throw task.Invalid("driveFolder", "must be a named remote and relative folder, e.g. drive:relay/product-a");
            if (folders.Any(folder => Overlaps(folder, task.DriveFolder, '/', StringComparison.OrdinalIgnoreCase)))
                throw task.Invalid("driveFolder", "overlaps another task");
            folders.Add(task.DriveFolder);

            if (task.WaitMinutes < 0)
                throw task.Invalid("waitMinutes", "must be non-negative");
            task.IncludeRules = Compile(task, task.Include, "include");
            task.ExcludeRules = Compile(task, task.Exclude, "exclude");
        }
        return config;
    }

    internal static bool Overlaps(string left, string right, char separator, StringComparison comparison) =>
        left.Equals(right, comparison) ||
        left.StartsWith(right.EndsWith(separator) ? right : right + separator, comparison) ||
        right.StartsWith(left.EndsWith(separator) ? left : left + separator, comparison);

    private static Regex[] Compile(ScanTask task, List<string>? patterns, string field) =>
        (patterns ?? []).Select(pattern =>
        {
            if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 256 ||
                pattern.IndexOfAny(['\\', ':', '[', ']', '{', '}', '\r', '\n']) >= 0)
                throw task.Invalid(field, "contains an invalid glob");

            var segments = pattern.Split('/');
            if (segments.Any(s => s is "" or "." or ".." || (s != "**" && s.Contains("**"))))
                throw task.Invalid(field, "contains an invalid glob segment");

            var expression = new System.Text.StringBuilder(@"\A");
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                var last = i == segments.Length - 1;
                if (segment == "**")
                    expression.Append(last ? ".*" : "(?:[^/]+/)*");
                else
                {
                    expression.Append(Regex.Escape(segment).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]"));
                    if (!last)
                        expression.Append('/');
                }
            }
            expression.Append(@"\z");
            return new Regex(expression.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant |
                RegexOptions.Singleline | RegexOptions.NonBacktracking);
        }).ToArray();
}

internal static class ProjectYaml
{
    public static T? Load<T>(string path)
    {
        try
        {
            using var reader = File.OpenText(path);
            return new DeserializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
                .WithDuplicateKeyChecking().Build().Deserialize<T>(reader);
        }
        catch (YamlException ex)
        {
            throw new InvalidDataException($"Invalid YAML near line {ex.Start.Line}. Check field names and values.", ex);
        }
    }
}

internal static class TaskIdentity
{
    public static bool IsValid(string? value) =>
        value is not null && Regex.IsMatch(value, @"\A[A-Za-z0-9_-]+\z");
}

internal sealed class ScanTask
{
    public string TaskId { get; set; } = "";
    public string SourceRoot { get; set; } = "";
    public string DriveFolder { get; set; } = "";
    public int WaitMinutes { get; set; } = 5;
    public bool DeleteSourceAfterPublish { get; set; }
    public bool BaseFolderManifest { get; set; }
    public List<string>? Include { get; set; }
    public List<string>? Exclude { get; set; }

    [YamlIgnore]
    public Regex[] IncludeRules { get; set; } = [];

    [YamlIgnore]
    public Regex[] ExcludeRules { get; set; } = [];

    public InvalidDataException Invalid(string field, string reason) =>
        new($"Task '{TaskId}': {field} {reason}.");
}
