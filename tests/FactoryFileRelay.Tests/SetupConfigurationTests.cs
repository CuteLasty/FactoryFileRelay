using FactoryFileRelay.Setup;
using Xunit;

namespace FactoryFileRelay.Tests;

public sealed class SetupConfigurationTests
{
    [Theory]
    [InlineData(true, "drive")]
    [InlineData(false, "drive.readonly")]
    public void OAuthCandidateUsesSuppliedClientAndRoleScope(bool upload, string scope)
    {
        var result = DriveOAuthConfiguration.Create("factory-drive", "test.apps.googleusercontent.com", "test-secret", upload);
        Assert.Equal($"[factory-drive]\ntype = drive\nclient_id = test.apps.googleusercontent.com\nclient_secret = test-secret\nscope = {scope}\n", result);
    }

    [Theory]
    [InlineData("", "test-secret")]
    [InlineData("test.apps.googleusercontent.com", "")]
    [InlineData("test.apps.googleusercontent.com", "secret\nscope = drive")]
    public void OAuthCandidateRejectsMissingCredentialsOrConfigInjection(string id, string secret)
    {
        Assert.Throws<ArgumentException>(() => DriveOAuthConfiguration.Create("factory-drive", id, secret, upload: false));
    }

    [Fact]
    public void OAuthCompletionRequiresRefreshTokenForSelectedRemote()
    {
        string[] lines =
        [
            "[other]", """token = {"refresh_token":"test"}""",
            "[factory-drive]", """token = {"access_token":"test"}"""
        ];
        Assert.False(DriveOAuthConfiguration.HasRefreshToken(lines, "factory-drive"));
        lines[3] = """token = {"refresh_token":"test"}""";
        Assert.True(DriveOAuthConfiguration.HasRefreshToken(lines, "factory-drive"));
    }

    [Theory]
    [InlineData(true, "scan.yaml")]
    [InlineData(false, "receive.yaml")]
    public void TaskDraftPathUsesRoleSpecificFileUnderApplicationDirectory(bool upload, string filename)
    {
        using var files = new TestDirectory();
        Assert.Equal(Path.Combine(files.Path, "FactoryFileRelay", "drafts", filename),
            TaskYamlEditor.DraftPath(files.Path, upload));
    }

    [Fact]
    public void TaskEditorRoundTripsScanAndPreservesRules()
    {
        using var files = new TestDirectory();
        var source = files.Write("scan.yaml", """
            tasks:
              - taskId: old
                sourceRoot: .
                driveFolder: drive:old
                waitMinutes: 15
                include: ['**/*.jpg']
            """);
        var row = Assert.Single(TaskYamlEditor.ReadAll(source, upload: true));
        var fields = row.Fields;
        Assert.Equal(files.Path, Path.TrimEndingDirectorySeparator(fields.LocalDirectory));
        TaskYamlEditor.SaveAll(source, source, upload: true, [row with { Fields = fields with { Id = "photos", DriveFolder = "relay/photos" } }]);
        var task = Assert.Single(ScanConfiguration.Load(source).Tasks);
        Assert.DoesNotContain(File.ReadAllLines(source), line => line == "...");
        Assert.Equal("photos", task.TaskId);
        Assert.Equal("drive:relay/photos", task.DriveFolder);
        Assert.Equal(15, task.WaitMinutes);
        Assert.Equal("**/*.jpg", Assert.Single(task.Include!));
    }

    [Fact]
    public void TaskEditorCreatesReceiveYamlThatExistingLoaderCanRead()
    {
        using var files = new TestDirectory();
        var incoming = Directory.CreateDirectory(Path.Combine(files.Path, "incoming")).FullName;
        Directory.CreateDirectory(Path.Combine(files.Path, "state"));
        var destination = Path.Combine(files.Path, TaskYamlEditor.FileName(upload: false));
        TaskYamlEditor.SaveAll(null, destination, upload: false, [new(new("photos", incoming, "drive", "relay/photos"), null)]);
        var task = Assert.Single(ReceiveConfiguration.Load(destination).Tasks);
        Assert.Equal("photos", task.TaskId);
        Assert.Equal(incoming, task.DestinationRoot);
        Assert.Equal("drive:relay/photos", task.DriveFolder);
    }

    [Fact]
    public void TaskEditorAddsRemovesAndRenamesWithoutMovingExistingRules()
    {
        using var files = new TestDirectory();
        var newRoot = Directory.CreateDirectory(Path.Combine(files.Path, "three")).FullName;
        Directory.CreateDirectory(Path.Combine(files.Path, "two"));
        var source = files.Write("scan.yaml", """
            tasks:
              - {taskId: one, sourceRoot: ./one, driveFolder: 'drive:relay/one', waitMinutes: 10}
              - {taskId: two, sourceRoot: ./two, driveFolder: 'drive:relay/two', waitMinutes: 20}
            """);
        var rows = TaskYamlEditor.ReadAll(source, upload: true);
        Assert.Equal(2, rows.Length);
        TaskYamlEditor.SaveAll(source, source, upload: true,
            [rows[1] with { Fields = rows[1].Fields with { Id = "renamed" } },
             new(new("three", newRoot, "drive", "relay/three"), null)]);
        var tasks = ScanConfiguration.Load(source).Tasks;
        Assert.Equal(new[] { "renamed", "three" }, tasks.Select(task => task.TaskId));
        Assert.Equal(20, tasks[0].WaitMinutes);
        Assert.Equal(5, tasks[1].WaitMinutes);
    }

    [Theory]
    [InlineData("ONE", "relay/two", false)]
    [InlineData("two", "relay/one/child", false)]
    [InlineData("two", "relay/two", true)]
    public void TaskEditorRejectsDuplicateOrOverlappingTasksWithoutReplacingFile(string secondId, string secondDrive,
        bool overlapLocal)
    {
        using var files = new TestDirectory();
        var one = Directory.CreateDirectory(Path.Combine(files.Path, "one")).FullName;
        var two = Directory.CreateDirectory(Path.Combine(overlapLocal ? one : files.Path, "two")).FullName;
        var output = files.Write("scan.yaml", "unchanged");
        Assert.Throws<ArgumentException>(() => TaskYamlEditor.SaveAll(null, output, upload: true,
            [new(new("one", one, "drive", "relay/one"), null), new(new(secondId, two, "drive", secondDrive), null)]));
        Assert.Equal("unchanged", File.ReadAllText(output));
    }

    [Fact]
    public void DriveListingAllowsOnlyUnambiguousDirectoryNames()
    {
        var entries = DriveFolderListing.Parse("""
            [{"Name":"Photos 2026","IsDir":true},{"Name":"file.jpg","IsDir":false},
             {"Name":"Duplicate","IsDir":true},{"Name":"duplicate","IsDir":true},
             {"Name":"../other","IsDir":true},{"Name":"測試","IsDir":true}]
            """);
        Assert.DoesNotContain(entries, entry => entry.Name == "file.jpg");
        Assert.Equal(3, entries.Count(entry => !entry.CanOpen));
        Assert.Contains(entries, entry => entry.Name == "Photos 2026" && entry.CanOpen);
        Assert.Contains(entries, entry => entry.Name == "測試" && entry.CanOpen);
    }

    [Fact]
    public void DriveListingAcceptsEmptyFoldersAndRejectsUnexpectedResponse()
    {
        Assert.Empty(DriveFolderListing.Parse("[]"));
        Assert.Throws<System.Text.Json.JsonException>(() => DriveFolderListing.Parse("{}"));
    }

    [Theory]
    [InlineData(true, "Upload")]
    [InlineData(false, "Receive")]
    public void BasicRequestPreservesRoleAndDriveMapping(bool upload, string role)
    {
        using var files = new TestDirectory();
        var rclone = files.Write("rclone.conf", "[drive]\ntype = drive");
        var request = SetupRequest.Create(upload, files.Path, "drive", "site/photos", rclone, null);
        Assert.Equal(role, request.Role);
        Assert.Equal(files.Path, request.LocalDirectory);
        Assert.Equal("drive", request.Remote);
        Assert.Equal("site/photos", request.DriveFolder);
    }

    [Theory]
    [InlineData("drive", "site/../other")]
    [InlineData("drive:", "site/photos")]
    [InlineData("drive", "/site/photos")]
    [InlineData("drive", "site/photos.")]
    public void BasicRequestRejectsAmbiguousRemoteMapping(string remote, string folder)
    {
        using var files = new TestDirectory();
        var rclone = files.Write("rclone.conf", "[drive]\ntype = drive");
        Assert.Throws<ArgumentException>(() => SetupRequest.Create(true, files.Path, remote, folder, rclone, null));
    }

    [Fact]
    public void ReceiveImportKeepsTaskPathsAndUsesManagedStateAndEndpoint()
    {
        using var files = new TestDirectory();
        Directory.CreateDirectory(System.IO.Path.Combine(files.Path, "one"));
        Directory.CreateDirectory(System.IO.Path.Combine(files.Path, "two"));
        var source = files.Write("input.yaml", """
            stateDirectory: ./old-state
            rcEndpoint: http://127.0.0.1:8572/
            tasks:
              - taskId: one
                destinationRoot: ./one
                driveFolder: drive:relay/one
              - taskId: two
                destinationRoot: ./two
                driveFolder: drive:relay/two
            """);
        var managed = Directory.CreateDirectory(System.IO.Path.Combine(files.Path, "managed")).FullName;
        Directory.CreateDirectory(System.IO.Path.Combine(managed, "state"));
        var target = System.IO.Path.Combine(managed, "relay.yaml");
        TaskConfigurationImport.Write(source, target, upload: false);
        Assert.DoesNotContain(File.ReadAllLines(target), line => line == "...");
        var configuration = ReceiveConfiguration.Load(target);
        Assert.Equal("http://127.0.0.1:5572/", configuration.RcEndpoint);
        Assert.Equal(System.IO.Path.Combine(managed, "state"), configuration.StateDirectory);
        Assert.Equal(new[] { "one", "two" }, configuration.Tasks.Select(task => task.TaskId));
        Assert.Equal(System.IO.Path.Combine(files.Path, "one"), configuration.Tasks[0].DestinationRoot);
        Assert.Equal("drive:relay/two", configuration.Tasks[1].DriveFolder);
    }

    [Fact]
    public void ReceiveImportRejectsCleanupWithoutProvisionedCredential()
    {
        using var files = new TestDirectory();
        var source = files.Write("input.yaml", """
            cleanupAfterReceive: true
            tasks:
              - taskId: photos
                destinationRoot: ./photos
                driveFolder: drive:relay/photos
            """);
        Assert.Throws<ArgumentException>(() => TaskConfigurationImport.Write(source,
            System.IO.Path.Combine(files.Path, "output.yaml"), upload: false));
    }

    private sealed class TestDirectory : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ffr-setup-test-").FullName;

        public string Write(string name, string contents)
        {
            var path = System.IO.Path.Combine(Path, name);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
