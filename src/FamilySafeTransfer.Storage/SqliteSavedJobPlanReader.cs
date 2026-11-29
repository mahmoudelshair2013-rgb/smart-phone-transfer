using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

public sealed partial class SqliteTransferJournal
{
    private static TransferPlan ParseSavedPlan(string json, SavedJobReference selection, CancellationToken token)
    {
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
        JsonElement root = document.RootElement;
        SavedProperties(root, "SchemaVersion", "JobId", "Digest", "Direction", "Mode", "VerificationPolicy",
            "AndroidPublicationPolicy", "Source", "Destination", "Capabilities", "Entries");
        if (root.GetProperty("SchemaVersion").GetInt32() != 2) throw new TransferJournalException("SAVED_JOB_PLAN_VERSION_UNSUPPORTED");
        JsonElement job = root.GetProperty("JobId"); SavedProperties(job, "Value");
        JobId jobId = new(job.GetProperty("Value").GetGuid());
        string digest = SavedText(root, "Digest", 64);
        if (jobId != selection.JobId || digest != selection.PlanDigest) throw new TransferJournalException("SAVED_JOB_SELECTION_CHANGED");
        TransferDirection direction = SavedEnum<TransferDirection>(root, "Direction");
        OperationMode mode = SavedEnum<OperationMode>(root, "Mode");
        VerificationPolicy verification = SavedEnum<VerificationPolicy>(root, "VerificationPolicy");
        AndroidPublicationPolicy publication = SavedEnum<AndroidPublicationPolicy>(root, "AndroidPublicationPolicy");
        if (mode != OperationMode.Copy || verification != VerificationPolicy.StrictSha256)
            throw new TransferJournalException("SAVED_JOB_PLAN_POLICY_UNSUPPORTED");
        Endpoint source = SavedEndpoint(root.GetProperty("Source"));
        Endpoint destination = SavedEndpoint(root.GetProperty("Destination"));
        JsonElement cap = root.GetProperty("Capabilities");
        SavedProperties(cap, "SupportsExact64BitStat", "SupportsStrictSha256", "SupportsBinaryReadback",
            "SupportsNoClobberCommit", "SupportsFreeSpaceQuery", "ProfileVersion");
        CapabilityProfile capabilities = new(cap.GetProperty("SupportsExact64BitStat").GetBoolean(),
            cap.GetProperty("SupportsStrictSha256").GetBoolean(), cap.GetProperty("SupportsBinaryReadback").GetBoolean(),
            cap.GetProperty("SupportsNoClobberCommit").GetBoolean(), cap.GetProperty("SupportsFreeSpaceQuery").GetBoolean(), SavedText(cap, "ProfileVersion", 256));
        JsonElement entries = root.GetProperty("Entries");
        if (entries.ValueKind != JsonValueKind.Array || entries.GetArrayLength() is < 1 or > MaximumSavedPlanEntries)
            throw new TransferJournalException("SAVED_JOB_ENTRY_COUNT_UNSUPPORTED");
        List<TransferEntry> restored = new(entries.GetArrayLength());
        foreach (JsonElement entry in entries.EnumerateArray())
        {
            token.ThrowIfCancellationRequested(); SavedProperties(entry, "SourcePath", "RelativePath", "Kind", "Length");
            string sourcePath = SavedText(entry, "SourcePath", TransferManifest.MaximumPathCharacters);
            if (source.Kind == EndpointKind.Windows) ValidateSavedWindowsPath(sourcePath);
            restored.Add(new(sourcePath,
                WindowsPathPolicy.ValidateRelativePath(SavedText(entry, "RelativePath", TransferManifest.MaximumPathCharacters)),
                SavedEnum<TransferEntryKind>(entry, "Kind"), entry.GetProperty("Length").GetInt64()));
        }
        TransferPlan plan = TransferPlan.Create(jobId, direction, mode, verification, source, destination, capabilities, restored, publication);
        if (plan.Digest != digest || SerializePlan(plan) != json)
            throw new TransferJournalException("SAVED_JOB_PLAN_CANONICAL_BINDING_MISMATCH");
        return plan;
    }

    private static Endpoint SavedEndpoint(JsonElement value)
    {
        SavedProperties(value, "Kind", "Root", "Device");
        EndpointKind kind = SavedEnum<EndpointKind>(value, "Kind");
        string root = SavedText(value, "Root", TransferManifest.MaximumPathCharacters);
        JsonElement device = value.GetProperty("Device");
        if (kind == EndpointKind.Windows)
        {
            if (device.ValueKind != JsonValueKind.Null) throw new DomainException("Saved Windows endpoint cannot name a phone.");
            ValidateSavedWindowsPath(root);
            return Endpoint.ForWindows(root);
        }
        SavedProperties(device, "Serial", "TransportId", "Model", "AndroidVersion", "MaskedSerial");
        JsonElement androidVersion = device.GetProperty("AndroidVersion");
        string? version = androidVersion.ValueKind == JsonValueKind.Null ? null : SavedText(device, "AndroidVersion", 128);
        DeviceIdentity identity = new(SavedText(device, "Serial", 256), SavedText(device, "TransportId", 128), SavedText(device, "Model", 256), version);
        CanonicalAndroidPath androidRoot = CanonicalAndroidPath.Parse(root);
        if (androidRoot.Canonical != root) throw new DomainException("Saved Android endpoint is not canonical.");
        return Endpoint.ForAndroid(androidRoot, identity);
    }

    private static void ValidateSavedWindowsPath(string path)
    {
        if (path.Length < 3 || !char.IsAsciiLetter(path[0]) || path[1] != ':' || path[2] != '\\'
            || path.Contains('/') || Path.GetFullPath(path) != path)
            throw new DomainException("Saved Windows path must be an ordinary canonical local drive path.");
        if (path.Length > 3) _ = WindowsPathPolicy.ValidateRelativePath(path[3..].TrimEnd('\\'));
    }

    private static string SavedText(JsonElement value, string name, int maximum)
    {
        string? text = value.GetProperty(name).GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > maximum || text.Any(char.IsControl))
            throw new DomainException("A saved job text field is outside its supported bounds.");
        return text;
    }

    private static T SavedEnum<T>(JsonElement value, string name) where T : struct, Enum
    {
        T result = (T)Enum.ToObject(typeof(T), value.GetProperty(name).GetInt32());
        if (!Enum.IsDefined(result)) throw new DomainException("Unknown saved job enum.");
        return result;
    }

    private static void SavedProperties(JsonElement value, params string[] names)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new DomainException("Saved job object expected.");
        HashSet<string> remaining = new(names, StringComparer.Ordinal);
        foreach (JsonProperty property in value.EnumerateObject())
            if (!remaining.Remove(property.Name)) throw new DomainException("Unknown or duplicate saved job property.");
        if (remaining.Count != 0) throw new DomainException("Saved job field is missing.");
    }
}
