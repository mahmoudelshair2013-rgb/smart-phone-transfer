using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

/// <summary>Created only for the separately accepted technical install in a reviewed Fast copy.</summary>
public sealed class FastSelectedReaderInstallApproval
{
    private int _spent;
    private FastSelectedReaderInstallApproval(FastCopyNameApproval review) => Review = review;

    public FastCopyNameApproval Review { get; }

    public static FastSelectedReaderInstallApproval ApproveForThisCopy(FastCopyNameApproval review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (!review.Decisions.Any(row => row.FinalRelativePath is not null
            && review.Review.Plan.Entries[row.EntryIndex].Kind == TransferEntryKind.File))
            throw new DomainException("FAST_SELECTED_INSTALL_NO_PAYLOAD");
        return new(review);
    }

    public void Claim()
    {
        if (Interlocked.Exchange(ref _spent, 1) != 0)
            throw new DomainException("FAST_SELECTED_INSTALL_APPROVAL_ALREADY_SPENT");
    }
}

/// <summary>Exact trust record for creating one private Android technical artifact, not a saved execution credential.</summary>
public sealed class FastSelectedReaderInstallIntent
{
    public FastSelectedReaderInstallIntent(FastSelectedReaderInstallApproval approval, FastDownloadPlanningSnapshot observed,
        Guid instance, string abi, int bytes, string sha256)
    {
        ArgumentNullException.ThrowIfNull(approval);
        ArgumentNullException.ThrowIfNull(observed);
        var review = approval.Review.Review;
        review.Admission.RequireObservedPlan(observed.Plan);
        if (!ReferenceEquals(review.Plan, observed.Plan) || instance == Guid.Empty || observed.Plan.JobId.Value == Guid.Empty
            || abi is not ("arm64-v8a" or "armeabi-v7a" or "x86_64") || bytes is < 1 or > 32768 || !JobActionRequest.IsDigest(sha256))
            throw new DomainException("FAST_SELECTED_INSTALL_INTENT_REFUSED");

        Job = observed.Plan.JobId; Instance = instance; Device = review.Admission.Device;
        Generation = review.Admission.LeaseGeneration; Destination = review.Admission.WindowsRoot;
        Abi = abi; Bytes = bytes; Sha256 = sha256;
        using var hash = new JobAuditHash("SmartPhoneTransfer/FastSelectedReaderInstall/v1");
        hash.Add(Job.ToString()); hash.Add(instance.ToString("N")); hash.Add(Generation.ToString("N"));
        hash.Add(Device.Serial); hash.Add(Device.TransportId); hash.Add(Device.Model); hash.Add(Device.AndroidVersion ?? "");
        hash.Add(observed.Plan.Digest); hash.Add(abi); hash.Add(bytes); hash.Add(sha256);
        foreach (var row in approval.Review.Decisions)
        {
            hash.Add(row.EntryIndex); hash.Add((int)row.Action); hash.Add(row.OriginalRelativePath); hash.Add(row.FinalRelativePath ?? "");
        }
        Digest = hash.Finish();
    }

    public JobId Job { get; }
    public Guid Instance { get; }
    public DeviceIdentity Device { get; }
    public Guid Generation { get; }
    public string Destination { get; }
    public string Abi { get; }
    public int Bytes { get; }
    public string Sha256 { get; }
    public string Digest { get; }
    public string RemoteDirectory => $"/data/local/tmp/.fst-selected-read-{Job}";
    public const int NameLength = 14;

    public static bool IsReaderName(string? name) => name is { Length: NameLength }
        && name.StartsWith(".reader-", StringComparison.Ordinal) && name[8..].All(char.IsAsciiLetterOrDigit);
}

/// <summary>Both methods return only after their respective create-new records have been flushed.</summary>
public interface IFastSelectedReaderInstallJournal
{
    public void Begin(FastSelectedReaderInstallIntent intent);
    public void ConfirmReadback(FastSelectedReaderInstallIntent intent, string executableName, string objectBinding);
}
