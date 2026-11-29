using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>A fresh, immutable allocation request. A journal observation is not an allocation request.</summary>
public sealed class StageCreationRequest
{
    public const int CurrentSchemaVersion = 1;

    private StageCreationRequest(TransferManifest manifest, int entryIndex, StageHandle stage)
    {
        Manifest = manifest;
        EntryIndex = entryIndex;
        Entry = RequireFile(manifest, entryIndex);
        ItemId = ItemIdFor(manifest, entryIndex);
        ApprovedFinalPath = FinalPathFor(manifest, entryIndex);
        ValidateObservation(manifest, entryIndex, stage);
        Stage = stage;
    }

    public TransferManifest Manifest { get; }
    public int EntryIndex { get; }
    public TransferEntry Entry { get; }
    public string ItemId { get; }
    public string ApprovedFinalPath { get; }
    public StageHandle Stage { get; }

    public static StageCreationRequest Create(TransferManifest manifest, int entryIndex)
    {
        string finalPath = FinalPathFor(manifest, entryIndex);
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
        StageHandle stage = new(manifest.Plan.JobId, manifest.Plan.Destination.Kind,
            StagePathFor(manifest.Plan.Destination.Kind, finalPath, manifest.Plan.JobId, token), token);
        return new(manifest, entryIndex, stage);
    }

    // The mapping, not enumeration order, identifies an item. Old jobs are never silently upgraded/replayed.
    public static string ItemIdFor(TransferManifest manifest, int entryIndex)
    {
        TransferEntry entry = RequireFile(manifest, entryIndex);
        string mapping = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(entry.DestinationRelativePath.ComparisonKey)));
        return manifest.Plan.Digest[..16] + "-" + mapping;
    }

    public void EnsureMatches(StageHandle observed)
    {
        if (observed != Stage) throw new DomainException("Allocated stage differs from its durable creation request.");
    }

    public static string FinalPathFor(TransferManifest manifest, int entryIndex)
    {
        TransferEntry entry = RequireFile(manifest, entryIndex);
        Endpoint destination = manifest.Plan.Destination;
        if (destination.Kind == EndpointKind.Android)
            return CanonicalAndroidPath.Parse(destination.Root.TrimEnd('/') + '/' + entry.DestinationRelativePath.Value.Replace('\\', '/')).Canonical;

        if (destination.Root.StartsWith("\\\\", StringComparison.Ordinal))
            throw new DomainException("Stage creation requires a local Windows destination.");
        string finalPath = Path.GetFullPath(Path.Combine(destination.Root, entry.DestinationRelativePath.Value));
        string prefix = destination.Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!finalPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new DomainException("Stage destination escaped its approved root.");
        return finalPath;
    }

    /// <summary>Checks binding only; does not establish present object identity or authorize replay/cleanup.</summary>
    public static void ValidateObservation(TransferManifest manifest, int entryIndex, StageHandle stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        string finalPath = FinalPathFor(manifest, entryIndex);
        if (stage.JobId != manifest.Plan.JobId || stage.Endpoint != manifest.Plan.Destination.Kind
            || stage.OwnershipToken is not { Length: 32 }
            || stage.OwnershipToken.Any(static c => c is not (>= '0' and <= '9') and not (>= 'a' and <= 'f'))
            || stage.OpaquePath is null || stage.OpaquePath.Length > TransferManifest.MaximumPathCharacters
            || stage.OpaquePath != StagePathFor(stage.Endpoint, finalPath, stage.JobId, stage.OwnershipToken))
            throw new DomainException("Stage observation does not match its job, endpoint and sibling mapping.");
    }

    private static TransferEntry RequireFile(TransferManifest manifest, int entryIndex)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if ((uint)entryIndex >= (uint)manifest.Plan.Entries.Count
            || manifest.Plan.Entries[entryIndex].Kind != TransferEntryKind.File)
            throw new DomainException("Stage creation requires an exact planned file entry.");
        return manifest.Plan.Entries[entryIndex];
    }

    private static string StagePathFor(EndpointKind endpoint, string finalPath, JobId jobId, string token)
    {
        string name = $".fst-stage-{jobId}-{token}.part";
        return endpoint == EndpointKind.Android
            ? CanonicalAndroidPath.Parse(finalPath[..finalPath.LastIndexOf('/')] + '/' + name).Canonical
            : Path.Combine(Path.GetDirectoryName(finalPath) ?? throw new DomainException("Missing stage parent."), name);
    }
}

public enum StageCreationState { IntentRecorded = 1, CreationConfirmed = 2 }

/// <summary>Historical evidence, not proof of current filesystem reality or permission to act.</summary>
public sealed record StageCreationObservation(string ItemId, string ManifestDigest, string SourcePath,
    string ApprovedFinalPath, StageHandle Stage, StageCreationState State,
    DateTimeOffset IntentRecordedUtc, DateTimeOffset? CreationConfirmedUtc);
