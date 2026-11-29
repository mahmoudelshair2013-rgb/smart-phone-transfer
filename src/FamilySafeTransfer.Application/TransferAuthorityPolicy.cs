using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum TransferOperation
{
    InventorySource = 1,
    ReadSource = 2,
    ReadDestinationEvidence = 3,
    PullPayloadToOwnedStage = 4,
    PushPayloadToOwnedStage = 5,
    CreateDestinationDirectory = 6,
    CreateOwnedStage = 7,
    WriteOwnedStage = 8,
    CommitOwnedStage = 9,
    DeleteOwnedStage = 10,
    RemoveSource = 11,
    DeleteArbitraryPath = 12,
    ExecuteArbitraryShell = 13,
    EnableWirelessTransport = 14,
}

public sealed record AuthorityRequest(
    JobId JobId,
    TransferDirection Direction,
    OperationMode Mode,
    TransferOperation Operation,
    EndpointKind TargetEndpoint,
    bool IsJournalOwnedStage,
    bool BoundDeviceIdentityMatches);

public sealed record AuthorizationDecision(bool Allowed, string Code, string Explanation)
{
    public static AuthorizationDecision Permit(string code) => new(true, code, string.Empty);

    public static AuthorizationDecision Deny(string code, string explanation) => new(false, code, explanation);
}

public static class TransferAuthorityPolicy
{
    public static AuthorizationDecision Authorize(AuthorityRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.JobId.Value == Guid.Empty)
        {
            return AuthorizationDecision.Deny("JobIdentityInvalid", "The operation is not bound to a valid job.");
        }

        if (IsNeverAllowed(request.Operation))
        {
            return AuthorizationDecision.Deny("OperationForbidden", "The requested capability is outside release-one authority.");
        }

        if (TouchesAndroid(request) && !request.BoundDeviceIdentityMatches)
        {
            return AuthorizationDecision.Deny("WrongDevice", "The selected Android device does not match the immutable job identity.");
        }

        EndpointKind source = request.Direction == TransferDirection.AndroidToWindows
            ? EndpointKind.Android
            : EndpointKind.Windows;
        EndpointKind destination = request.Direction == TransferDirection.AndroidToWindows
            ? EndpointKind.Windows
            : EndpointKind.Android;

        if (request.Operation is TransferOperation.InventorySource or TransferOperation.ReadSource)
        {
            return request.TargetEndpoint == source
                ? AuthorizationDecision.Permit("SourceReadAllowed")
                : AuthorizationDecision.Deny("SourceRoleMismatch", "The read target is not the immutable source endpoint.");
        }

        if (request.Operation == TransferOperation.ReadDestinationEvidence)
        {
            return request.TargetEndpoint == destination
                ? AuthorizationDecision.Permit("DestinationEvidenceReadAllowed")
                : AuthorizationDecision.Deny("DestinationRoleMismatch", "Destination evidence must be read from the immutable destination endpoint.");
        }

        if (request.Mode == OperationMode.VerifyOnly)
        {
            return AuthorizationDecision.Deny("VerifyOnlyMutation", "Verify-only mode cannot create, write, commit, or clean staging objects.");
        }

        if (request.TargetEndpoint != destination)
        {
            return AuthorizationDecision.Deny("DestinationRoleMismatch", "Mutation is permitted only on the immutable destination endpoint.");
        }

        if (request.Operation == TransferOperation.PullPayloadToOwnedStage)
        {
            return request.Direction == TransferDirection.AndroidToWindows && request.IsJournalOwnedStage
                ? AuthorizationDecision.Permit("DownloadToOwnedStageAllowed")
                : AuthorizationDecision.Deny("PullScopeViolation", "Pull is restricted to an owned Windows staging object in download direction.");
        }

        if (request.Operation == TransferOperation.PushPayloadToOwnedStage)
        {
            return request.Direction == TransferDirection.WindowsToAndroid && request.IsJournalOwnedStage
                ? AuthorizationDecision.Permit("UploadToOwnedStageAllowed")
                : AuthorizationDecision.Deny("PushScopeViolation", "Push is restricted to an owned Android staging object in upload direction.");
        }

        if (request.Operation is TransferOperation.CreateOwnedStage
            or TransferOperation.WriteOwnedStage
            or TransferOperation.CommitOwnedStage
            or TransferOperation.DeleteOwnedStage)
        {
            return request.IsJournalOwnedStage
                ? AuthorizationDecision.Permit("OwnedStageMutationAllowed")
                : AuthorizationDecision.Deny("StageOwnershipMissing", "Staging mutation requires validated journal ownership.");
        }

        if (request.Operation == TransferOperation.CreateDestinationDirectory)
        {
            return AuthorizationDecision.Permit("DestinationDirectoryAllowed");
        }

        return AuthorizationDecision.Deny("OperationNotModeled", "The requested operation has no explicit authority rule.");
    }

    private static bool IsNeverAllowed(TransferOperation operation) => operation is
        TransferOperation.RemoveSource
        or TransferOperation.DeleteArbitraryPath
        or TransferOperation.ExecuteArbitraryShell
        or TransferOperation.EnableWirelessTransport;

    private static bool TouchesAndroid(AuthorityRequest request) =>
        request.TargetEndpoint == EndpointKind.Android
        || request.Operation is TransferOperation.PullPayloadToOwnedStage or TransferOperation.PushPayloadToOwnedStage;
}

