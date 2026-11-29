using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class TransferAuthorityPolicyTests
{
    [Theory]
    [InlineData(TransferOperation.RemoveSource)]
    [InlineData(TransferOperation.DeleteArbitraryPath)]
    [InlineData(TransferOperation.ExecuteArbitraryShell)]
    [InlineData(TransferOperation.EnableWirelessTransport)]
    public void Authorize_DeniesCapabilitiesOutsideReleaseOne(TransferOperation operation)
    {
        AuthorizationDecision result = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            operation,
            EndpointKind.Android,
            owned: false));

        Assert.False(result.Allowed);
        Assert.Equal("OperationForbidden", result.Code);
    }

    [Fact]
    public void Authorize_DownloadAllowsPullOnlyToOwnedWindowsStage()
    {
        AuthorizationDecision owned = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            TransferOperation.PullPayloadToOwnedStage,
            EndpointKind.Windows,
            owned: true));
        AuthorizationDecision unknown = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            TransferOperation.PullPayloadToOwnedStage,
            EndpointKind.Windows,
            owned: false));

        Assert.True(owned.Allowed);
        Assert.False(unknown.Allowed);
    }

    [Fact]
    public void Authorize_UploadAllowsPushOnlyToOwnedAndroidStage()
    {
        AuthorizationDecision owned = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.WindowsToAndroid,
            OperationMode.Copy,
            TransferOperation.PushPayloadToOwnedStage,
            EndpointKind.Android,
            owned: true));
        AuthorizationDecision directFinalPath = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.WindowsToAndroid,
            OperationMode.Copy,
            TransferOperation.PushPayloadToOwnedStage,
            EndpointKind.Android,
            owned: false));

        Assert.True(owned.Allowed);
        Assert.False(directFinalPath.Allowed);
        Assert.Equal("PushScopeViolation", directFinalPath.Code);
    }

    [Fact]
    public void Authorize_VerifyOnlyDeniesAllDestinationMutation()
    {
        AuthorizationDecision decision = TransferAuthorityPolicy.Authorize(Request(
            TransferDirection.WindowsToAndroid,
            OperationMode.VerifyOnly,
            TransferOperation.CreateOwnedStage,
            EndpointKind.Android,
            owned: true));

        Assert.False(decision.Allowed);
        Assert.Equal("VerifyOnlyMutation", decision.Code);
    }

    [Fact]
    public void Authorize_DeniesAndroidOperationWhenBoundDeviceChanges()
    {
        AuthorityRequest request = Request(
            TransferDirection.WindowsToAndroid,
            OperationMode.Copy,
            TransferOperation.PushPayloadToOwnedStage,
            EndpointKind.Android,
            owned: true) with
        {
            BoundDeviceIdentityMatches = false,
        };

        AuthorizationDecision decision = TransferAuthorityPolicy.Authorize(request);

        Assert.False(decision.Allowed);
        Assert.Equal("WrongDevice", decision.Code);
    }

    private static AuthorityRequest Request(
        TransferDirection direction,
        OperationMode mode,
        TransferOperation operation,
        EndpointKind target,
        bool owned) => new(
            JobId.New(),
            direction,
            mode,
            operation,
            target,
            owned,
            BoundDeviceIdentityMatches: true);
}

