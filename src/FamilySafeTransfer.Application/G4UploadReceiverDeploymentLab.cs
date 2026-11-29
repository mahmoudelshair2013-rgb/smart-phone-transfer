#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed record G4ReceiverSession(JobId Job, DeviceIdentity Device, CanonicalAndroidPath Root, Guid Generation);

public sealed class G4ReceiverInstallIntent
{
    private const string RootPrefix = "/storage/emulated/0/SmartPhoneTransfer-FastUpload-";
    private const string ExecutablePrefix = ".receiver-";
    public const int ExecutableNameLength = 16;

    public G4ReceiverInstallIntent(TransferPlan plan, G4ReceiverSession session, string abi, int bytes, string sha256)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(session);
        string root = session.Root.Canonical;
        if (plan.JobId.Value == Guid.Empty || session.Job != plan.JobId || session.Generation == Guid.Empty
            || plan.Direction != TransferDirection.WindowsToAndroid || plan.Mode != OperationMode.Copy
            || plan.VerificationPolicy != VerificationPolicy.ExplicitSizeOnlyUnverified
            || plan.AndroidPublicationPolicy != AndroidPublicationPolicy.AtomicNoReplace
            || plan.Destination.Device != session.Device || plan.Destination.Root != root
            || !root.StartsWith(RootPrefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(root.AsSpan(RootPrefix.Length), "N", out Guid run) || run == Guid.Empty || root != RootPrefix + run.ToString("N")
            || abi is not ("arm64-v8a" or "armeabi-v7a" or "x86_64")
            || bytes is < 1 or > 32768 || !JobActionRequest.IsDigest(sha256))
            throw new TransferJournalException("FAST_UPLOAD_HELPER_INTENT_SCOPE_REFUSED");

        Session = session;
        PlanDigest = plan.Digest;
        LocalSourceRoot = plan.Source.Root;
        Abi = abi;
        Bytes = bytes;
        Sha256 = sha256;
        TargetDirectory = DirectoryFor(session.Job);
        ExecutableTemplate = TargetDirectory + "/" + ExecutablePrefix + "XXXXXX";
        using JobAuditHash hash = new("SmartPhoneTransfer/LabReceiverInstallIntent/v3");
        hash.Add(plan.Digest); hash.Add(session.Job.ToString()); hash.Add(root); hash.Add(session.Generation.ToString("N"));
        hash.Add(session.Device.Serial); hash.Add(session.Device.TransportId); hash.Add(session.Device.Model);
        hash.Add(session.Device.AndroidVersion ?? ""); hash.Add(TargetDirectory); hash.Add(ExecutableTemplate); hash.Add(abi); hash.Add(bytes); hash.Add(sha256);
        Digest = hash.Finish();
    }

    public G4ReceiverSession Session { get; }
    public string PlanDigest { get; }
    public string LocalSourceRoot { get; }
    public string Abi { get; }
    public int Bytes { get; }
    public string Sha256 { get; }
    public string TargetDirectory { get; }
    public string ExecutableTemplate { get; }
    public string Digest { get; }

    public static bool IsExecutableName(string? name)
    {
        if (name is null || name.Length != ExecutableNameLength || !name.StartsWith(ExecutablePrefix, StringComparison.Ordinal))
            return false;
        foreach (char c in name.AsSpan(ExecutablePrefix.Length))
            if (!char.IsAsciiLetterOrDigit(c)) return false;
        return true;
    }

    public static string ExecutablePathFor(JobId job, string name)
    {
        if (job.Value == Guid.Empty || !IsExecutableName(name))
            throw new TransferJournalException("FAST_UPLOAD_HELPER_EXECUTABLE_NAME_REFUSED");
        return DirectoryFor(job) + "/" + name;
    }

    private static string DirectoryFor(JobId job) => $"/data/local/tmp/fst-upload-stage-{job}";
}

public enum G4ReceiverInstallOutcome { CreatedNew = 1, NameOccupied = 2, Uncertain = 3 }
public sealed record G4ReceiverInstallEffect(G4ReceiverSession Session, string ExecutableName, G4ReceiverInstallOutcome Outcome);
public sealed record G4ReceiverInstallObservation(G4ReceiverSession Session, string ExecutableName, int Bytes,
    string Sha256, int Mode, bool RegularNoFollow, bool ParentIsPrivate);

public sealed class G4ReceiverInstallProof
{
    internal G4ReceiverInstallProof(G4ReceiverInstallIntent intent, G4ReceiverInstallObservation observation)
    {
        IntentDigest = intent.Digest;
        ExecutableName = observation.ExecutableName;
        using JobAuditHash hash = new("SmartPhoneTransfer/LabReceiverInstallObservation/v2");
        hash.Add(intent.Digest); hash.Add(ExecutableName); hash.Add(observation.Bytes); hash.Add(observation.Sha256); hash.Add(observation.Mode);
        Digest = hash.Finish();
    }
    public string IntentDigest { get; }
    public string ExecutableName { get; }
    public string Digest { get; }
}

/// <summary>Each successful method returns only after the corresponding record has been flushed.</summary>
public interface IG4ReceiverInstallJournal
{
    public void Begin(G4ReceiverInstallIntent intent);
    public void Confirm(G4ReceiverInstallIntent intent, G4ReceiverInstallProof proof);
}

/// <summary>Exact new-file effect plus independent readback. No generic path, shell, recovery or delete capability.</summary>
public interface IG4ReceiverInstallTransport
{
    public ValueTask<G4ReceiverSession> ObserveSessionAsync(CancellationToken token);
    public ValueTask<G4ReceiverInstallEffect> InstallNewAsync(G4ReceiverInstallIntent intent, ReadOnlyMemory<byte> bytes, CancellationToken token);
    public ValueTask<G4ReceiverInstallObservation> ReadBackAsync(G4ReceiverInstallIntent intent, string executableName, CancellationToken token);
}

public static class G4UploadReceiverDeploymentLab
{
    public static async ValueTask<G4ReceiverInstallProof> ExecuteAsync(G4ReceiverInstallIntent intent,
        ReadOnlyMemory<byte> localBytes, IG4ReceiverInstallTransport transport, IG4ReceiverInstallJournal journal, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(journal);
        token.ThrowIfCancellationRequested();
        if (localBytes.Length != intent.Bytes) throw new TransferJournalException("FAST_UPLOAD_HELPER_LOCAL_LENGTH_CHANGED");
        byte[] snapshot = localBytes.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(snapshot), Convert.FromHexString(intent.Sha256)))
            throw new TransferJournalException("FAST_UPLOAD_HELPER_LOCAL_DIGEST_CHANGED");

        await RequireSessionAsync().ConfigureAwait(false);
        journal.Begin(intent); // No remote effect before this returns, including on a partially written intent.
        await RequireSessionAsync().ConfigureAwait(false);
        G4ReceiverInstallEffect effect = await transport.InstallNewAsync(intent, snapshot, token).ConfigureAwait(false);
        if (effect.Session != intent.Session || !G4ReceiverInstallIntent.IsExecutableName(effect.ExecutableName)
            || effect.Outcome != G4ReceiverInstallOutcome.CreatedNew)
            throw new TransferJournalException("FAST_UPLOAD_HELPER_EFFECT_UNCONFIRMED");

        await RequireSessionAsync().ConfigureAwait(false);
        G4ReceiverInstallObservation observed = await transport.ReadBackAsync(intent, effect.ExecutableName, token).ConfigureAwait(false);
        if (observed.Session != intent.Session || observed.ExecutableName != effect.ExecutableName || observed.Bytes != intent.Bytes
            || observed.Sha256 != intent.Sha256 || observed.Mode != 448 /* octal 0700 */
            || !observed.RegularNoFollow || !observed.ParentIsPrivate)
            throw new TransferJournalException("FAST_UPLOAD_HELPER_READBACK_UNCONFIRMED");
        await RequireSessionAsync().ConfigureAwait(false);
        G4ReceiverInstallProof proof = new(intent, observed);
        journal.Confirm(intent, proof);
        token.ThrowIfCancellationRequested();
        return proof;

        async ValueTask RequireSessionAsync()
        {
            token.ThrowIfCancellationRequested();
            if (await transport.ObserveSessionAsync(token).ConfigureAwait(false) != intent.Session)
                throw new TransferJournalException("FAST_UPLOAD_HELPER_SESSION_CHANGED");
            token.ThrowIfCancellationRequested();
        }
    }
}
#endif
