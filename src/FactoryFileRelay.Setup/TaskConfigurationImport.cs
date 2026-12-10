using YamlDotNet.RepresentationModel;

namespace FactoryFileRelay.Setup;

internal static class TaskConfigurationImport
{
    public static void Write(string source, string destination, bool upload)
    {
        var document = new YamlStream();
        using (var reader = File.OpenText(source))
            document.Load(reader);
        if (document.Documents.Count != 1 || document.Documents[0].RootNode is not YamlMappingNode root ||
            !root.Children.TryGetValue(new YamlScalarNode("tasks"), out var tasks) || tasks is not YamlSequenceNode sequence)
            throw new ArgumentException("匯入檔案必須是包含 tasks 的 YAML。");

        var key = new YamlScalarNode(upload ? "sourceRoot" : "destinationRoot");
        var baseDirectory = Path.GetDirectoryName(Path.GetFullPath(source))!;
        foreach (var task in sequence)
        {
            if (task is not YamlMappingNode map || !map.Children.TryGetValue(key, out var folder) ||
                folder is not YamlScalarNode { Value: { Length: > 0 } value })
                throw new ArgumentException("YAML 任務缺少此角色所需的本機目錄。");
            map.Children[key] = new YamlScalarNode(Path.GetFullPath(value, baseDirectory));
        }

        if (!upload)
        {
            if (root.Children.TryGetValue(new YamlScalarNode("cleanupAfterReceive"), out var cleanup) &&
                cleanup is not YamlScalarNode { Value: "false" })
                throw new ArgumentException("設定程式支援基本接收。啟用中繼自動清理的 YAML 請依既有部署流程配置憑證。");
            root.Children[new YamlScalarNode("stateDirectory")] = new YamlScalarNode("./state");
            root.Children[new YamlScalarNode("rcEndpoint")] = new YamlScalarNode("http://127.0.0.1:5572/");
        }

        using var writer = File.CreateText(destination);
        TaskYamlEditor.WriteDocument(document, writer);
    }
}
