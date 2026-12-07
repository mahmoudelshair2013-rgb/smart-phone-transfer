#if FST_G4_JOURNAL_LAB
using System.Text;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal sealed record G4UploadPublicationReceipt(G4UploadUsbScope Scope, CanonicalAndroidPath FinalPath, ulong Inode, long Length)
{
    internal string Assurance => "LENGTH_ONLY_CONTENT_NOT_VERIFIED";
}

internal static partial class G4FastUploadStageChannelLab
{
    private static readonly UTF8Encoding StrictFinalUtf8 = new(false, true);

    // No durable journal or physical authorization is manufactured here. The
    // physical peer must continue to refuse this purpose until separately qualified.
    internal static ValueTask<G4UploadPublicationReceipt> PublishObservedStageAsync(G4UploadStageAttempt attempt,
        G4UploadStageReceipt streamed, CanonicalAndroidPath final, IG4UploadStagePeer peer, CancellationToken token,
        TimeSpan? testInactivity = null)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(attempt);
        ArgumentNullException.ThrowIfNull(streamed);
        ArgumentNullException.ThrowIfNull(final);
        ArgumentNullException.ThrowIfNull(peer);

        string parent = attempt.Parent.Path.Canonical, path = final.Canonical;
        int separator = path.LastIndexOf('/');
        string leaf = path[(separator + 1)..];
        if (separator <= 0 || path[..separator] != parent || !attempt.Scope.Root.Contains(final) || leaf.Length == 0
            || leaf.StartsWith(".fst-", StringComparison.OrdinalIgnoreCase) || final == attempt.Stage.Path
            || peer.ExecutableName != attempt.ExecutableName)
            throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_SCOPE_REFUSED");
        byte[] leafBytes, fullPath;
        try { leafBytes = StrictFinalUtf8.GetBytes(leaf); fullPath = StrictFinalUtf8.GetBytes(path); }
        catch (EncoderFallbackException) { throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_SCOPE_REFUSED"); }
        if (leafBytes.Length > 255 || fullPath.Length > 1024)
            throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_SCOPE_REFUSED");

        var stage = new G4UploadStageAddress(attempt.Scope, attempt.Parent.Path, attempt.Stage.Path);
        string executable = G4UploadStageAddress.RequireExecutablePath(attempt.Scope, attempt.ExecutableName);
        string service = FormattableString.Invariant(
            $"shell,v2,raw:exec {executable} --publish-stage-lab {stage.EncodedPath} {Convert.ToBase64String(fullPath)} {attempt.Stage.Device:x16} {attempt.Parent.Inode:x16} {attempt.Stage.Inode:x16} {attempt.Length:x16}");
        byte[] expected = attempt.ExpectedPublicationReceipt(leafBytes);
        attempt.ClaimPublication(streamed);
        return WithLeaseAsync(attempt.Scope, peer, G4UploadWirePurpose.PublishStage, service, testInactivity ?? DefaultInactivity,
            async (wire, stop) =>
            {
                byte[] observed = await ReadPositiveExitAsync(wire, expected.Length, null, stop.Token).ConfigureAwait(false);
                if (!observed.AsSpan().SequenceEqual(expected))
                    throw new AdbTransportException("FAST_UPLOAD_PUBLICATION_RECEIPT_MISMATCH");
                return new G4UploadPublicationReceipt(attempt.Scope, final, attempt.Stage.Inode, attempt.Length);
            }, token);
    }
}
#endif
