#if FST_G4_JOURNAL_LAB
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

internal static class G4UploadPinnedHelperDeploymentLab
{
    // Nothing currently binds this typed install-effect interface to a live handset.
    internal static async ValueTask<G4ReceiverInstallProof> DeployAsync(TransferPlan plan, G4UploadUsbScope scope,
        string exactAbi, Stream helper, IG4ReceiverInstallTransport transport, IG4ReceiverInstallJournal journal, CancellationToken token)
    {
        G4UploadStageAddress.ValidateScope(scope);
        G4UploadHelperPin pin = G4UploadHelperPin.ForAbi(exactAbi);
        var intent = new G4ReceiverInstallIntent(plan, new(scope.Job, scope.Device, scope.Root, scope.Generation),
            pin.Abi, pin.Length, pin.Sha256);
        byte[] bytes = await pin.ReadVerifiedBytesAsync(helper, token).ConfigureAwait(false);
        return await G4UploadReceiverDeploymentLab.ExecuteAsync(intent, bytes, transport, journal, token).ConfigureAwait(false);
    }
}
#endif
