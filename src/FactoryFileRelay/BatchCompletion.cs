using System.Text.Json;
using System.Text.RegularExpressions;

namespace FactoryFileRelay;

internal interface IBaseFolderCompletionReader
{
    Task<byte[]> ReadBaseCompletionAsync(string batch, CancellationToken token);
}

internal interface IBaseFolderCompletionWriter : IUploadTransferRelay, IBaseFolderCompletionReader
{
    Task WriteBaseCompletionAsync(string batch, byte[] contents, CancellationToken token);
}

internal sealed record BatchCompletion(int Version, string BatchId, PublicationMember[] Members)
{
    public const int MaxBytes = 1_048_576;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static bool IsBatchId(string path) => Regex.IsMatch(path, @"\A[0-9]+\z");
    public static string FileName(string batch) => IsBatchId(batch) ? batch + ".txt"
        : throw new ArgumentException("Invalid completion batch.", nameof(batch));

    public static byte[] Encode(string batch, string directoryId, IReadOnlyList<PublicationMember> members)
    {
        PublicationReconciler.ValidateManifest(batch, directoryId, members);
        var data = JsonSerializer.SerializeToUtf8Bytes(new BatchCompletion(1, batch,
            members.OrderBy(member => member.Path, StringComparer.Ordinal).ToArray()), Json);
        if (data.Length > MaxBytes)
            throw new InvalidDataException("Completion manifest exceeds the supported size.");
        return data;
    }

    public static BatchCompletion Decode(byte[] data, string batch, string directoryId)
    {
        if (data.Length is 0 or > MaxBytes)
            throw new InvalidDataException("Invalid completion manifest size.");
        try
        {
            var manifest = JsonSerializer.Deserialize<BatchCompletion>(data, Json);
            if (manifest is null || manifest.Version != 1 || manifest.BatchId != batch)
                throw new InvalidDataException("Invalid completion manifest identity.");
            _ = Encode(batch, directoryId, manifest.Members);
            return manifest;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Invalid completion manifest.", ex);
        }
    }

    public static bool Matches(IReadOnlyList<PublicationMember> members, IReadOnlyList<RcItem> entries)
    {
        var files = entries.Where(entry => !entry.IsDir).ToArray();
        if (files.Length != members.Count || files.Select(file => file.Path).Distinct(StringComparer.OrdinalIgnoreCase).Count() != files.Length)
            return false;
        var byPath = files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        return members.All(member => byPath.TryGetValue(member.Path, out var file) &&
            TransferIntegrity.Compare(new FileFingerprint(member.Size, member.Sha256), file.Size, file.Hashes) == IntegrityResult.Match);
    }

}
