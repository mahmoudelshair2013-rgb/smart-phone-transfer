using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class TransferPlanTests
{
    [Fact]
    public void Create_RejectsEndpointRolesThatDoNotMatchDirection()
    {
        Assert.Throws<DomainException>(() => TransferPlan.Create(
            JobId.New(),
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            VerificationPolicy.StrictSha256,
            TestData.WindowsEndpoint,
            TestData.AndroidEndpoint,
            TestData.StrictCapabilities,
            [TestData.File()]));
    }

    [Fact]
    public void Create_RejectsEmptySelection()
    {
        Assert.Throws<DomainException>(() => TransferPlan.Create(
            JobId.New(),
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            VerificationPolicy.StrictSha256,
            TestData.AndroidEndpoint,
            TestData.WindowsEndpoint,
            TestData.StrictCapabilities,
            []));
    }

    [Fact]
    public void Create_RejectsDestinationCollisionUsingWindowsComparisonIdentity()
    {
        TransferEntry first = TestData.File(destination: "DCIM/Photo.jpg");
        TransferEntry second = new(
            "/storage/emulated/0/Other/photo.jpg",
            WindowsPathPolicy.ValidateRelativePath("dcim/photo.JPG"),
            TransferEntryKind.File,
            42);

        Assert.Throws<DomainException>(() => TransferPlan.Create(
            JobId.New(),
            TransferDirection.AndroidToWindows,
            OperationMode.Copy,
            VerificationPolicy.StrictSha256,
            TestData.AndroidEndpoint,
            TestData.WindowsEndpoint,
            TestData.StrictCapabilities,
            [first, second]));
    }

    [Fact]
    public void Digest_IsDeterministicAndIndependentOfInputEnumerationOrder()
    {
        TransferEntry first = TestData.File();
        TransferEntry second = new(
            "/storage/emulated/0/Download/file.bin",
            WindowsPathPolicy.ValidateRelativePath("Download/file.bin"),
            TransferEntryKind.File,
            99);

        TransferPlan planA = CreatePlan([first, second]);
        TransferPlan planB = CreatePlan([second, first]);

        Assert.Equal(planA.Digest, planB.Digest);
        Assert.Equal(64, planA.Digest.Length);
    }

    [Fact]
    public void Entries_AreDefensivelyCopied()
    {
        TransferEntry original = TestData.File();
        TransferEntry replacement = TestData.File("/storage/emulated/0/new.jpg", "new.jpg");
        TransferEntry[] mutableInput = [original];
        TransferPlan plan = CreatePlan(mutableInput);

        mutableInput[0] = replacement;

        Assert.Equal(original, plan.Entries[0]);
    }

    [Fact]
    public void ExplicitPublicationApproval_ChangesImmutablePlanDigest()
    {
        TransferPlan Plan(AndroidPublicationPolicy policy) => TransferPlan.Create(JobId.New(),
            TransferDirection.WindowsToAndroid, OperationMode.Copy, VerificationPolicy.StrictSha256,
            TestData.WindowsEndpoint, TestData.AndroidEndpoint, TestData.StrictCapabilities,
            [TestData.File()], policy);

        TransferPlan atomic = Plan(AndroidPublicationPolicy.AtomicNoReplace);
        TransferPlan approved = Plan(AndroidPublicationPolicy.ExplicitExclusiveCreate);

        Assert.NotEqual(atomic.Digest, approved.Digest);
        Assert.Equal(AndroidPublicationPolicy.AtomicNoReplace, atomic.AndroidPublicationPolicy);
        Assert.Equal(AndroidPublicationPolicy.ExplicitExclusiveCreate, approved.AndroidPublicationPolicy);
    }

    [Fact]
    public void Download_CannotAdoptAndroidExclusivePublicationApproval() => Assert.Throws<DomainException>(() =>
        TransferPlan.Create(JobId.New(), TransferDirection.AndroidToWindows, OperationMode.Copy,
            VerificationPolicy.StrictSha256, TestData.AndroidEndpoint, TestData.WindowsEndpoint,
            TestData.StrictCapabilities, [TestData.File()], AndroidPublicationPolicy.ExplicitExclusiveCreate));

    private static TransferPlan CreatePlan(IEnumerable<TransferEntry> entries) => TransferPlan.Create(
        JobId.New(),
        TransferDirection.AndroidToWindows,
        OperationMode.Copy,
        VerificationPolicy.StrictSha256,
        TestData.AndroidEndpoint,
        TestData.WindowsEndpoint,
        TestData.StrictCapabilities,
        entries);
}

