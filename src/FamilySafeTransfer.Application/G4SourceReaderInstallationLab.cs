#if FST_G4_JOURNAL_LAB
using System.Security.Cryptography;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public sealed class G4SourceReaderInstallIntent
{
    public G4SourceReaderInstallIntent(FastDescriptorPlanningSnapshotLab approved, Guid instance,
        string abi, int bytes, string sha256)
    {
        ArgumentNullException.ThrowIfNull(approved);
        var admission = approved.Admission;
        TransferPlan plan = approved.Snapshot.Plan;
        admission.RequireObservedPlan(plan);
        string root = admission.SourceRoot.Canonical;
        const string prefix = "/storage/emulated/0/SmartPhoneTransfer-FastRead-";
        if (instance == Guid.Empty || !root.StartsWith(prefix, StringComparison.Ordinal)
            || !Guid.TryParseExact(root.AsSpan(prefix.Length), "N", out Guid fixture) || fixture == Guid.Empty
            || root != prefix + fixture.ToString("N") || abi is not ("arm64-v8a" or "armeabi-v7a" or "x86_64")
            || bytes is < 1 or > 32768 || !JobActionRequest.IsDigest(sha256))
            throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_INTENT_REFUSED");
        Job = plan.JobId; Instance = instance; Device = admission.Device; Generation = admission.LeaseGeneration;
        Root = root; DestinationRoot = admission.WindowsRoot; PlanDigest = plan.Digest;
        Abi = abi; Bytes = bytes; Sha256 = sha256;
        using JobAuditHash hash = new("SmartPhoneTransfer/DescriptorInstallIntent/v1");
        hash.Add(Job.ToString()); hash.Add(Instance.ToString("N")); hash.Add(Generation.ToString("N")); hash.Add(Root);
        hash.Add(Device.Serial); hash.Add(Device.TransportId); hash.Add(Device.Model); hash.Add(Device.AndroidVersion ?? "");
        hash.Add(PlanDigest); hash.Add(DestinationRoot); hash.Add(abi); hash.Add(bytes); hash.Add(sha256);
        Digest = hash.Finish();
    }

    public JobId Job { get; }
    public Guid Instance { get; }
    public DeviceIdentity Device { get; }
    public Guid Generation { get; }
    public string Root { get; }
    public string DestinationRoot { get; }
    public string PlanDigest { get; }
    public string Abi { get; }
    public int Bytes { get; }
    public string Sha256 { get; }
    public string Digest { get; }
    public string RemoteDirectory => $"/data/local/tmp/.fst-fast-read-{Job}";
    public const int NameLength = 14;

    public static bool IsExecutableName(string? name) => name is { Length: NameLength }
        && name.StartsWith(".reader-", StringComparison.Ordinal) && name[8..].All(char.IsAsciiLetterOrDigit);
}

public sealed class G4SourceReaderInstallProof
{
    internal G4SourceReaderInstallProof(G4SourceReaderInstallIntent intent, string name)
    {
        IntentDigest = intent.Digest;
        ExecutableName = name;
    }
    public string IntentDigest { get; }
    public string ExecutableName { get; }
}

/// <summary>Successful calls return only after their exact row is flushed.</summary>
public interface IG4SourceReaderInstallJournal
{
    public void Begin(G4SourceReaderInstallIntent intent);
    public void Confirm(G4SourceReaderInstallIntent intent, G4SourceReaderInstallProof proof);
}

/// <summary>One new-name installation and independent fixed evidence readback. No generic shell or mutation API.</summary>
public interface IG4SourceReaderInstallTransport
{
    public ValueTask RequireCurrentAsync(G4SourceReaderInstallIntent intent, CancellationToken token);
    public ValueTask<string> InstallAsync(G4SourceReaderInstallIntent intent, ReadOnlyMemory<byte> verifiedBytes, CancellationToken token);
    public ValueTask RequireReadbackAsync(G4SourceReaderInstallIntent intent, string name, CancellationToken token);
}

public static class G4SourceReaderInstallationLab
{
    public static async ValueTask<G4SourceReaderInstallProof> ExecuteAsync(G4SourceReaderInstallIntent intent,
        ReadOnlyMemory<byte> local, IG4SourceReaderInstallTransport transport, IG4SourceReaderInstallJournal journal, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(transport);
        ArgumentNullException.ThrowIfNull(journal);
        token.ThrowIfCancellationRequested();
        if (local.Length != intent.Bytes) throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_BYTES_REFUSED");
        byte[] snapshot = local.ToArray();
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(snapshot), Convert.FromHexString(intent.Sha256)))
            throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_BYTES_REFUSED");

        await CheckAsync().ConfigureAwait(false);
        journal.Begin(intent);
        await CheckAsync().ConfigureAwait(false);
        string name = await transport.InstallAsync(intent, snapshot, token).ConfigureAwait(false);
        if (!G4SourceReaderInstallIntent.IsExecutableName(name)) throw new TransferJournalException("FAST_DESCRIPTOR_INSTALL_NAME_UNCONFIRMED");
        await CheckAsync().ConfigureAwait(false);
        await transport.RequireReadbackAsync(intent, name, token).ConfigureAwait(false);
        await CheckAsync().ConfigureAwait(false);
        var proof = new G4SourceReaderInstallProof(intent, name);
        journal.Confirm(intent, proof);
        await CheckAsync().ConfigureAwait(false);
        return proof;

        async ValueTask CheckAsync()
        {
            token.ThrowIfCancellationRequested();
            await transport.RequireCurrentAsync(intent, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
    }
}
#endif
