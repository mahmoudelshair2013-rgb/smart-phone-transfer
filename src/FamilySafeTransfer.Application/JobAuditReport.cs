using System.Collections.ObjectModel;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum JobAuditEntryStatus { Matched = 1, SourceChanged = 2, DestinationMissing = 3, DestinationChanged = 4, ReadFailed = 5 }

public sealed class JobAuditEntry
{
    private JobAuditEntry(JobAuditDefinition definition, string intentDigest, int index,
        JobAuditEntryStatus status, FileEvidence[] files)
    {
        files = files.ToArray();
        if ((uint)index >= (uint)definition.Manifest.Plan.Entries.Count || !Enum.IsDefined(status))
            throw new DomainException("Unknown audit entry or status.");
        TransferEntry entry = definition.Manifest.Plan.Entries[index];
        if (status == JobAuditEntryStatus.ReadFailed)
        {
            if (files.Length != 0) throw new DomainException("An unread audit entry cannot claim file observations.");
        }
        else if (entry.Kind == TransferEntryKind.Directory)
        {
            if (status != JobAuditEntryStatus.Matched || files.Length != 0)
                throw new DomainException("Directory audit observations have an invalid shape.");
        }
        else
        {
            if (files.Length is < 1 or > 2) throw new DomainException("File audit requires a source observation.");
            foreach (FileEvidence file in files) PublicationEvidence.ValidateFile(file);
            JobAuditEntryStatus observed = !PublicationEvidence.Matches(definition.Manifest.SourceEvidence[entry.SourcePath], files[0])
                ? JobAuditEntryStatus.SourceChanged : files.Length == 1 ? JobAuditEntryStatus.DestinationMissing
                : PublicationEvidence.Matches(files[0], files[1]) ? JobAuditEntryStatus.Matched : JobAuditEntryStatus.DestinationChanged;
            if (observed != status) throw new DomainException("Audit status contradicts the recorded content observations.");
        }
        EntryKey = entry.DestinationRelativePath.ComparisonKey;
        Kind = entry.Kind;
        Status = status;
        Files = Array.AsReadOnly(files);
        IntentDigest = intentDigest;
        ManifestDigest = definition.Manifest.Digest;
        using JobAuditHash hash = new("SmartPhoneTransfer/JobAuditEntry/v1");
        hash.Add(definition.Manifest.Digest); hash.Add(intentDigest); hash.Add(EntryKey);
        hash.Add(entry.SourcePath); hash.Add(entry.DestinationRelativePath.Value); hash.Add((int)entry.Kind);
        hash.Add((int)status); hash.Add(files.Length);
        foreach (FileEvidence file in files) hash.Add(file);
        Digest = hash.Finish();
    }

    public string EntryKey { get; }
    public TransferEntryKind Kind { get; }
    public JobAuditEntryStatus Status { get; }
    public IReadOnlyList<FileEvidence> Files { get; }
    public string IntentDigest { get; }
    public string ManifestDigest { get; }
    public string Digest { get; }

    public static JobAuditEntry ObserveFile(JobAuditRequest request, int index, FileEvidence source, FileEvidence? destination)
    {
        if ((uint)index >= (uint)request.Definition.Manifest.Plan.Entries.Count) throw new DomainException("Unknown audit file index.");
        TransferEntry entry = request.Definition.Manifest.Plan.Entries[index];
        if (entry.Kind != TransferEntryKind.File) throw new DomainException("A directory cannot acquire file audit evidence.");
        PublicationEvidence.ValidateFile(source);
        JobAuditEntryStatus status = !PublicationEvidence.Matches(request.Definition.Manifest.SourceEvidence[entry.SourcePath], source)
            ? JobAuditEntryStatus.SourceChanged : destination is null ? JobAuditEntryStatus.DestinationMissing
            : PublicationEvidence.Matches(source, destination) ? JobAuditEntryStatus.Matched : JobAuditEntryStatus.DestinationChanged;
        return new(request.Definition, request.Digest, index, status, destination is null ? [source] : [source, destination]);
    }
    public static JobAuditEntry ObserveDirectory(JobAuditRequest request, int index)
    {
        if ((uint)index >= (uint)request.Definition.Manifest.Plan.Entries.Count) throw new DomainException("Unknown audit directory index.");
        if (request.Definition.Manifest.Plan.Entries[index].Kind != TransferEntryKind.Directory)
            throw new DomainException("A file cannot acquire directory audit evidence.");
        return new(request.Definition, request.Digest, index, JobAuditEntryStatus.Matched, []);
    }
    public static JobAuditEntry ReadFailed(JobAuditRequest request, int index) =>
        new(request.Definition, request.Digest, index, JobAuditEntryStatus.ReadFailed, []);

    // Reconstructs evidence only, never a live audit/copy/recovery request.
    public static JobAuditEntry Restore(JobAuditDefinition definition, string intentDigest, int index,
        JobAuditEntryStatus status, FileEvidence[] files) => new(definition, intentDigest, index, status, files);
}

public sealed class JobAuditScope
{
    private JobAuditScope(JobAuditDefinition definition, string intentDigest, string observedDigest,
        int files, int directories, int unsupported, bool complete, string code)
    {
        if (observedDigest is not { Length: 64 } || observedDigest.Any(static c => !Uri.IsHexDigit(c))
            || files < 0 || directories < 0 || unsupported < 0
            || (long)files + directories + unsupported > TransferManifest.MaximumEntries)
            throw new DomainException("Source-scope summary is invalid or exceeds its bound.");
        PublicationEvidence.ValidateCommitResult(new(CommitOutcome.Uncertain, code));
        ObservedDigest = observedDigest; Files = files; Directories = directories; Unsupported = unsupported;
        Complete = complete; EvidenceCode = code; IntentDigest = intentDigest;
        Exact = complete && observedDigest == definition.ExpectedScopeDigest && files == definition.ExpectedFiles
            && directories == definition.ExpectedDirectories && unsupported == 0;
        using JobAuditHash hash = new("SmartPhoneTransfer/JobAuditScope/v1");
        hash.Add(intentDigest); hash.Add(observedDigest); hash.Add(files); hash.Add(directories); hash.Add(unsupported);
        hash.Add(complete); hash.Add(code); Digest = hash.Finish();
    }
    public string ObservedDigest { get; }
    public int Files { get; }
    public int Directories { get; }
    public int Unsupported { get; }
    public bool Complete { get; }
    public bool Exact { get; }
    public string EvidenceCode { get; }
    public string IntentDigest { get; }
    public string Digest { get; }

    public static JobAuditScope Capture(JobAuditRequest request, IEnumerable<AuditSourceEntry> observed,
        bool complete, string code)
    {
        Dictionary<string, AuditSourceKind> entries = new(StringComparer.Ordinal);
        int files = 0, directories = 0, unsupported = 0;
        foreach (AuditSourceEntry entry in observed)
        {
            request.Definition.EnsureSelectedPath(entry.Path);
            if (!Enum.IsDefined(entry.Kind) || entries.Count >= TransferManifest.MaximumEntries
                || !entries.TryAdd(request.Definition.SourceKey(entry.Path), entry.Kind))
                throw new DomainException("Source-scope listing is duplicated, invalid or too large.");
            if (entry.Kind == AuditSourceKind.File) files++;
            else if (entry.Kind == AuditSourceKind.Directory) directories++;
            else unsupported++;
        }
        string digest = JobAuditDefinition.ScopeDigest(entries.Select(static pair => (pair.Key, pair.Value)));
        return new(request.Definition, request.Digest, digest, files, directories, unsupported, complete, code);
    }
    public static JobAuditScope Restore(JobAuditDefinition definition, string intentDigest, string observedDigest,
        int files, int directories, int unsupported, bool complete, string code) =>
        new(definition, intentDigest, observedDigest, files, directories, unsupported, complete, code);
}

public sealed class JobAuditReport
{
    private JobAuditReport(JobAuditDefinition definition, string intentDigest, IEnumerable<JobAuditEntry> entries,
        JobAuditScope scope, bool hadPipelineFailures)
    {
        Definition = definition; IntentDigest = intentDigest; Scope = scope; HadPipelineFailures = hadPipelineFailures;
        Dictionary<string, JobAuditEntry> copy = new(StringComparer.Ordinal);
        foreach (JobAuditEntry entry in entries)
        {
            _ = definition.IndexForKey(entry.EntryKey);
            if (entry.IntentDigest != intentDigest || entry.ManifestDigest != definition.Manifest.Digest || !copy.TryAdd(entry.EntryKey, entry))
                throw new DomainException("Audit must contain exactly one bound observation per planned entry.");
        }
        if (copy.Count != definition.Manifest.Plan.Entries.Count || scope.IntentDigest != intentDigest)
            throw new DomainException("Audit coverage or source-scope binding is incomplete.");
        Entries = new ReadOnlyDictionary<string, JobAuditEntry>(copy);
        using JobAuditHash hash = new("SmartPhoneTransfer/JobAuditReport/v1");
        hash.Add(intentDigest); hash.Add(hadPipelineFailures); hash.Add(scope.Digest); hash.Add(copy.Count);
        foreach (JobAuditEntry entry in copy.Values.OrderBy(static item => item.EntryKey, StringComparer.Ordinal)) hash.Add(entry.Digest);
        Digest = hash.Finish();
    }
    public JobAuditDefinition Definition { get; }
    public string IntentDigest { get; }
    public JobAuditScope Scope { get; }
    public bool HadPipelineFailures { get; }
    public IReadOnlyDictionary<string, JobAuditEntry> Entries { get; }
    public string Digest { get; }
    public static JobAuditReport Create(JobAuditRequest request, IEnumerable<JobAuditEntry> entries,
        JobAuditScope scope, bool hadPipelineFailures) => new(request.Definition, request.Digest, entries, scope, hadPipelineFailures);
    public static JobAuditReport Restore(JobAuditDefinition definition, string intentDigest, IEnumerable<JobAuditEntry> entries,
        JobAuditScope scope, bool hadPipelineFailures) => new(definition, intentDigest, entries, scope, hadPipelineFailures);
}
