using System.Globalization;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record JobAuditPipelineItem(string EntryKey, TransferItemState? State, long Version, Guid? ActiveIntentId,
    DateTimeOffset? UpdatedUtc, string? PublicationDigest, string? ReadbackDigest, bool PublicationQualified);

public sealed record JobAuditPipelineCounts(long Checkpoints, long UnresolvedIntents, long Stages,
    long Creations, long Publications, long Results, long Readbacks);

public sealed record JobAuditConclusion(Guid AuditId, JobOutcome Outcome, int CopiedFiles, int ExistingFiles,
    int MatchedDirectories, int FailedEntries, bool ScopeExact, string ReportDigest, string PipelineDigest,
    string Digest, string EvidenceCode, DateTimeOffset CompletedUtc)
{
    public static JobAuditConclusion Calculate(Guid auditId, JobAuditReport report,
        IReadOnlyList<JobAuditPipelineItem> pipeline, JobAuditPipelineCounts counts, DateTimeOffset completedUtc)
    {
        Dictionary<string, JobAuditPipelineItem> items = new(StringComparer.Ordinal);
        foreach (JobAuditPipelineItem item in pipeline)
        {
            int index = report.Definition.IndexForKey(item.EntryKey);
            if (report.Definition.Manifest.Plan.Entries[index].Kind != TransferEntryKind.File
                || !items.TryAdd(item.EntryKey, item) || item.Version < 0)
                throw new DomainException("Audit pipeline evidence has unknown or duplicate items.");
        }
        if (auditId == Guid.Empty || items.Count != report.Definition.ExpectedFiles)
            throw new DomainException("Audit pipeline coverage is incomplete.");
        long[] totals = [counts.Checkpoints, counts.UnresolvedIntents, counts.Stages, counts.Creations,
            counts.Publications, counts.Results, counts.Readbacks];
        if (totals.Any(static total => total is < 0 or > TransferManifest.MaximumEntries))
            throw new DomainException("Audit pipeline count exceeds its bound.");

        int copied = 0, existing = 0, newCheckpoints = 0;
        bool qualified = !report.HadPipelineFailures && report.Scope.Exact;
        using JobAuditHash proof = new("SmartPhoneTransfer/JobAuditPipeline/v1");
        proof.Add(report.IntentDigest);
        foreach (long total in totals) proof.Add(total);
        foreach (JobAuditPipelineItem item in items.Values.OrderBy(static value => value.EntryKey, StringComparer.Ordinal))
        {
            proof.Add(item.EntryKey); proof.Add(item.State is null ? 0 : (int)item.State.Value); proof.Add(item.Version);
            proof.Add(item.ActiveIntentId?.ToString("N") ?? string.Empty);
            proof.Add(item.UpdatedUtc?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? string.Empty);
            proof.Add(item.PublicationDigest ?? string.Empty); proof.Add(item.ReadbackDigest ?? string.Empty); proof.Add(item.PublicationQualified);
            bool matched = report.Entries[item.EntryKey].Status == JobAuditEntryStatus.Matched;
            bool resolved = item.ActiveIntentId is null && item.Version > 0 && item.UpdatedUtc is not null;
            if (item.State == TransferItemState.Verified)
            {
                newCheckpoints++;
                bool valid = resolved && item.PublicationQualified && item.PublicationDigest is { Length: 64 } && item.ReadbackDigest is { Length: 64 };
                if (matched && valid) copied++;
                qualified &= valid;
            }
            else if (item.State == TransferItemState.AlreadyVerified)
            {
                bool valid = resolved && item.PublicationDigest is null && item.ReadbackDigest is null && !item.PublicationQualified;
                if (matched && valid) existing++;
                qualified &= valid;
            }
            else qualified = false;
        }
        qualified &= counts.Checkpoints == report.Definition.ExpectedFiles && counts.UnresolvedIntents == 0
            && new[] { counts.Stages, counts.Creations, counts.Publications, counts.Results, counts.Readbacks }
                .All(total => total == newCheckpoints);
        int failed = report.Entries.Values.Count(static item => item.Status != JobAuditEntryStatus.Matched);
        int directories = report.Entries.Values.Count(static item => item.Kind == TransferEntryKind.Directory && item.Status == JobAuditEntryStatus.Matched);
        qualified &= failed == 0 && copied + existing == report.Definition.ExpectedFiles;
        JobOutcome outcome = qualified ? JobOutcome.Verified : JobOutcome.NeedsAttention;
        string code = qualified ? "JOB_AUDIT_VERIFIED" : "JOB_AUDIT_REQUIRES_REVIEW";
        string pipelineDigest = proof.Finish();
        DateTimeOffset utc = completedUtc.ToUniversalTime();
        string digest = Bind(auditId, report.Digest, pipelineDigest, outcome, copied, existing, directories, failed, report.Scope.Exact, code, utc);
        return new(auditId, outcome, copied, existing, directories, failed, report.Scope.Exact,
            report.Digest, pipelineDigest, digest, code, utc);
    }

    public bool IsBoundTo(JobAuditRequest request, JobAuditReport report)
    {
        int failed = report.Entries.Values.Count(static item => item.Status != JobAuditEntryStatus.Matched);
        int directories = report.Entries.Values.Count(static item => item.Kind == TransferEntryKind.Directory && item.Status == JobAuditEntryStatus.Matched);
        if (AuditId != request.AuditId || ReportDigest != report.Digest || ScopeExact != report.Scope.Exact
            || FailedEntries != failed || MatchedDirectories != directories || CopiedFiles < 0 || ExistingFiles < 0
            || (long)CopiedFiles + ExistingFiles > report.Definition.ExpectedFiles || CompletedUtc.Offset != TimeSpan.Zero
            || PipelineDigest is not { Length: 64 } || PipelineDigest.Any(static c => !Uri.IsHexDigit(c))
            || Outcome is not (JobOutcome.Verified or JobOutcome.NeedsAttention)
            || EvidenceCode != (Outcome == JobOutcome.Verified ? "JOB_AUDIT_VERIFIED" : "JOB_AUDIT_REQUIRES_REVIEW")) return false;
        if (Outcome == JobOutcome.Verified && (report.HadPipelineFailures || !ScopeExact || failed != 0
            || CopiedFiles + ExistingFiles != report.Definition.ExpectedFiles)) return false;
        return Digest == Bind(AuditId, ReportDigest, PipelineDigest, Outcome, CopiedFiles, ExistingFiles,
            MatchedDirectories, FailedEntries, ScopeExact, EvidenceCode, CompletedUtc);
    }

    private static string Bind(Guid auditId, string report, string pipeline, JobOutcome outcome, int copied,
        int existing, int directories, int failed, bool scopeExact, string code, DateTimeOffset utc)
    {
        using JobAuditHash binding = new("SmartPhoneTransfer/JobAuditConclusion/v1");
        binding.Add(auditId.ToString("N")); binding.Add(report); binding.Add(pipeline); binding.Add((int)outcome);
        binding.Add(copied); binding.Add(existing); binding.Add(directories); binding.Add(failed); binding.Add(scopeExact);
        binding.Add(code); binding.Add(utc.ToString("O", CultureInfo.InvariantCulture));
        return binding.Finish();
    }
}

/// <summary>Latest durable audit observation; incomplete or later failed attempts never inherit older success.</summary>
public sealed record JobAuditObservation(Guid AuditId, long Revision, string ManifestDigest, string IntentDigest,
    DateTimeOffset StartedUtc, JobAuditReport? Report, JobAuditConclusion? Conclusion, bool ActionEvidenceRequired = false);
