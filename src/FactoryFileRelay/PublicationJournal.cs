using System.Text.Json;

namespace FactoryFileRelay;

internal sealed record PublicationIntent(string Scope, string DirectoryId, PublicationMember[] Members,
    bool CompletionMarker = false, bool BaseFolderMarker = false);

internal sealed class PublicationJournal(WorkStore store, PublicationReconciler reconciler, string scope)
{
    public bool Exists(string taskId, string batch) => store.Find(Key(taskId, batch)) is not null;

    public decimal PublishedBytes(string taskId, string batch)
    {
        var record = store.Find(Key(taskId, batch));
        if (record?.Status != WorkStatus.Completed)
            throw new InvalidOperationException("Publication is not confirmed.");
        return ReadIntent(record).Members.Sum(member => (decimal)member.Size);
    }

    // A caller may issue the initial rename only after this insert succeeds.
    public bool TryPrepare(string taskId, string batch, string directoryId, IReadOnlyList<PublicationMember> members,
        bool completionMarker = false, bool baseFolderMarker = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        var snapshot = members.ToArray();
        PublicationReconciler.ValidateManifest(batch, directoryId, snapshot);
        return store.TryBegin(Key(taskId, batch),
            JsonSerializer.Serialize(new PublicationIntent(scope, directoryId, snapshot, completionMarker, baseFolderMarker)));
    }

    public async Task<PublicationObservation> RecoverAsync(string taskId, string batch, CancellationToken cancellationToken,
        bool requireBaseFolder = false)
    {
        var key = Key(taskId, batch);
        var record = store.Find(key) ?? throw new InvalidOperationException("Publication intent was not saved.");
        var intent = ReadIntent(record);
        if (string.IsNullOrWhiteSpace(scope) || !string.Equals(scope, intent.Scope, StringComparison.Ordinal))
            throw new InvalidOperationException("Publication scope differs from the saved intent.");

        if (requireBaseFolder && !intent.BaseFolderMarker)
            return PublicationObservation.NeedsReview;
        if (record.Status == WorkStatus.Completed)
            return PublicationObservation.Published;
        if (record.Status == WorkStatus.NeedsReview)
            return PublicationObservation.NeedsReview;

        var observation = intent.BaseFolderMarker
            ? await reconciler.ObserveBaseFolderMarkerAsync(batch, intent.DirectoryId, intent.Members, cancellationToken)
            : intent.CompletionMarker
            ? await reconciler.ObserveMarkerAsync(batch, intent.DirectoryId, intent.Members, cancellationToken)
            : await reconciler.ObserveAsync(batch, intent.DirectoryId, intent.Members, cancellationToken);
        if (observation == PublicationObservation.Published && !store.TrySaveResult(key, WorkStatus.Completed))
            throw new InvalidOperationException("Publication status changed during recovery.");

        // Inconclusive snapshots and RC failures leave the intent pending for later read-only checks.
        return observation;
    }

    private static PublicationIntent ReadIntent(WorkRecord record)
    {
        try
        {
            var intent = JsonSerializer.Deserialize<PublicationIntent>(record.Intent) ?? throw new JsonException();
            PublicationReconciler.ValidateManifest(record.Key.BatchId, intent.DirectoryId, intent.Members);
            return intent;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            throw new InvalidDataException("Saved publication intent is invalid.", ex);
        }
    }

    private static WorkKey Key(string taskId, string batch) => new(WorkOperation.Publication, taskId, batch, "");
}
