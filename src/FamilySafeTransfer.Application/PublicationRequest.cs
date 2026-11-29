using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>A live publication request, not a command reconstructed from journal observations.</summary>
public sealed class PublicationRequest
{
    public const int CurrentSchemaVersion = 1;

    private PublicationRequest(StageCreationRequest creation, FileEvidence sourceBefore, FileEvidence staged, FileEvidence sourceAfter)
    {
        Creation = creation;
        SourceBefore = sourceBefore;
        Staged = staged;
        SourceAfter = sourceAfter;
        Digest = PublicationEvidence.IntentDigest(creation.Manifest, creation.EntryIndex, creation.Stage,
            sourceBefore, staged, sourceAfter);
    }

    public StageCreationRequest Creation { get; }
    public FileEvidence SourceBefore { get; }
    public FileEvidence Staged { get; }
    public FileEvidence SourceAfter { get; }
    public string Digest { get; }

    public static PublicationRequest Create(StageCreationRequest creation, FileEvidence sourceBefore,
        FileEvidence staged, FileEvidence sourceAfter)
    {
        ArgumentNullException.ThrowIfNull(creation);
        return new(creation, sourceBefore, staged, sourceAfter);
    }
}

/// <summary>Pure evidence validation/binding; these methods grant no allocation, replay or deletion authority.</summary>
public static class PublicationEvidence
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    public const int MaximumCodeLength = 128;

    public static string IntentDigest(TransferManifest manifest, int entryIndex, StageHandle stage,
        FileEvidence sourceBefore, FileEvidence staged, FileEvidence sourceAfter)
    {
        StageCreationRequest.ValidateObservation(manifest, entryIndex, stage);
        ValidateFile(sourceBefore);
        ValidateFile(staged);
        ValidateFile(sourceAfter);
        FileEvidence anchor = manifest.SourceEvidence[manifest.Plan.Entries[entryIndex].SourcePath];
        if (!Matches(anchor, sourceBefore) || !Matches(sourceBefore, staged) || !Matches(sourceBefore, sourceAfter))
            throw new DomainException("Publication requires matching current source, stage and immutable source anchors.");
        return Fingerprint("SmartPhoneTransfer/PublicationIntent/v1",
            [manifest.Digest, manifest.Plan.JobId.ToString(), StageCreationRequest.ItemIdFor(manifest, entryIndex),
             StageCreationRequest.FinalPathFor(manifest, entryIndex), stage.Endpoint.ToString(), stage.OpaquePath, stage.OwnershipToken],
            [sourceBefore, staged, sourceAfter]);
    }

    public static string ReadbackDigest(string intentDigest, FileEvidence sourceAtFinal, FileEvidence finalDestination)
    {
        if (intentDigest is not { Length: 64 } || intentDigest.Any(static c => !Uri.IsHexDigit(c)))
            throw new DomainException("Readback requires an identified publication intent.");
        ValidateFile(sourceAtFinal);
        ValidateFile(finalDestination);
        return Fingerprint("SmartPhoneTransfer/PublicationReadback/v1", [intentDigest], [sourceAtFinal, finalDestination]);
    }

    public static bool Matches(FileEvidence first, FileEvidence second) =>
        first.Length == second.Length && first.Digest == second.Digest;

    public static void ValidateCommitResult(CommitResult result)
    {
        if (result is null || !Enum.IsDefined(result.Outcome) || result.EvidenceCode is not { Length: > 0 and <= MaximumCodeLength }
            || result.EvidenceCode.Any(static c => c is not (>= 'A' and <= 'Z') and not (>= '0' and <= '9') and not '_'))
            throw new DomainException("Publication result requires a known outcome and bounded machine evidence code.");
    }

    public static void ValidateFile(FileEvidence evidence)
    {
        if (evidence is null || evidence.Digest.Value is not { Length: 64 }
            || evidence.Digest.Value.Any(static c => !Uri.IsHexDigit(c))
            || evidence.Method.Length > TransferManifest.MaximumEvidenceMethodLength || evidence.Method.Any(char.IsControl))
            throw new DomainException("Publication evidence requires complete bounded file observations.");
        try { _ = StrictUtf8.GetByteCount(evidence.Method); }
        catch (EncoderFallbackException) { throw new DomainException("Publication evidence must be valid Unicode."); }
    }

    private static string Fingerprint(string domain, string[] identity, FileEvidence[] files)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        Append(hash, domain);
        foreach (string field in identity) Append(hash, field);
        foreach (FileEvidence file in files)
        {
            Append(hash, file.Length.ToString(CultureInfo.InvariantCulture));
            Append(hash, file.Digest.Value);
            Append(hash, file.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture));
            Append(hash, file.Method);
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    private static void Append(IncrementalHash hash, string value)
    {
        if (value.Length > TransferManifest.MaximumPathCharacters) throw new DomainException("Publication binding field is too long.");
        byte[] encoded;
        try { encoded = StrictUtf8.GetBytes(value); }
        catch (EncoderFallbackException) { throw new DomainException("Publication binding must be valid Unicode."); }
        hash.AppendData(Encoding.ASCII.GetBytes(encoded.Length.ToString(CultureInfo.InvariantCulture)));
        hash.AppendData(":"u8);
        hash.AppendData(encoded);
        hash.AppendData("|"u8);
    }
}

public sealed record PublicationObservedResult(CommitOutcome Outcome, string EvidenceCode, DateTimeOffset RecordedUtc);

public sealed record PublicationFinalReadback(FileEvidence SourceAtFinal, FileEvidence FinalDestination,
    string Digest, bool MatchesExpected, DateTimeOffset RecordedUtc);

/// <summary>Historical evidence only: neither current filesystem proof nor whole-job verification.</summary>
public sealed record PublicationObservation(string ItemId, string ManifestDigest, string IntentDigest,
    StageHandle Stage, string ApprovedFinalPath, FileEvidence SourceBefore, FileEvidence Staged,
    FileEvidence SourceAfter, DateTimeOffset IntentRecordedUtc, PublicationObservedResult? Result,
    PublicationFinalReadback? Readback);
