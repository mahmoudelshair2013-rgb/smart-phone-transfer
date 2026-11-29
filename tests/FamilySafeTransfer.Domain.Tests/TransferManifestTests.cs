using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Domain.Tests;

public sealed class TransferManifestTests
{
    private const string Source = "/storage/emulated/0/one.bin";
    private static readonly DateTimeOffset Observed = new(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void ContentEvidence_IsCopiedAndCannotBeChangedByCaller()
    {
        TransferPlan plan = Plan();
        Dictionary<string, FileEvidence> input = new() { [Source] = Evidence() };
        TransferManifest manifest = TransferManifest.Create(plan, input);
        input[Source] = Evidence('b');
        Assert.Equal(new string('a', 64), manifest.SourceEvidence[Source].Digest.Value);
        Assert.Throws<NotSupportedException>(() =>
            ((IDictionary<string, FileEvidence>)manifest.SourceEvidence).Clear());
    }

    [Fact]
    public void Digest_IsDeterministicRegardlessOfEvidenceAndEntryOrder()
    {
        TransferEntry other = new("/storage/emulated/0/اثنان😀.bin",
            WindowsPathPolicy.ValidateRelativePath("اثنان😀.bin"), TransferEntryKind.File, 42);
        JobId job = JobId.New();
        TransferPlan first = Plan(job, [Entry(), other]);
        TransferPlan second = Plan(job, [other, Entry()]);
        TransferManifest a = TransferManifest.Create(first, new Dictionary<string, FileEvidence>
            { [Source] = Evidence(), [other.SourcePath] = Evidence('b') });
        TransferManifest b = TransferManifest.Create(second, new Dictionary<string, FileEvidence>
            { [other.SourcePath] = Evidence('b'), [Source] = Evidence() });
        Assert.Equal(a.Digest, b.Digest);
        Assert.Equal(64, a.Digest.Length);
    }

    [Fact]
    public void SameLengthChangedContent_ChangesContentIdentity()
    {
        TransferPlan plan = Plan();
        Assert.NotEqual(Manifest(plan, Evidence()).Digest, Manifest(plan, Evidence('b')).Digest);
    }

    [Fact]
    public void ObservationTimeAndMethod_ArePartOfEvidenceIdentity()
    {
        TransferPlan plan = Plan();
        string original = Manifest(plan, Evidence()).Digest;
        Assert.NotEqual(original, Manifest(plan, new(42, new(new string('a', 64)), Observed.AddSeconds(1), "Fixture/SHA-256")).Digest);
        Assert.NotEqual(original, Manifest(plan, new(42, new(new string('a', 64)), Observed, "Other/SHA-256")).Digest);
    }

    [Fact]
    public void JobIdentity_IsBoundEvenWhenMetadataPlanDigestsMatch()
    {
        TransferPlan first = Plan();
        TransferPlan second = Plan();
        Assert.Equal(first.Digest, second.Digest);
        Assert.NotEqual(Manifest(first, Evidence()).Digest, Manifest(second, Evidence()).Digest);
    }

    [Fact]
    public void CapabilitiesOmittedFromLegacyDigest_AreStillContentBound()
    {
        JobId job = JobId.New();
        TransferPlan first = Plan(job);
        TransferPlan second = TransferPlan.Create(job, first.Direction, first.Mode, first.VerificationPolicy,
            first.Source, first.Destination, first.Capabilities with { SupportsFreeSpaceQuery = false }, first.Entries);
        Assert.Equal(first.Digest, second.Digest);
        Assert.NotEqual(Manifest(first, Evidence()).Digest, Manifest(second, Evidence()).Digest);
    }

    [Fact]
    public void MissingFileEvidence_IsRejected() => Assert.Throws<DomainException>(() =>
        TransferManifest.Create(Plan(), new Dictionary<string, FileEvidence>()));

    [Fact]
    public void ExtraUnplannedEvidence_IsRejected() => Assert.Throws<DomainException>(() =>
        TransferManifest.Create(Plan(), new Dictionary<string, FileEvidence>
            { [Source] = Evidence(), ["/storage/emulated/0/extra.bin"] = Evidence() }));

    [Fact]
    public void WrongLengthEvidence_IsRejected() => Assert.Throws<DomainException>(() =>
        Manifest(Plan(), new(41, new(new string('a', 64)), Observed, "Fixture/SHA-256")));

    [Fact]
    public void CaseInsensitiveInputDictionary_CannotHideWrongAndroidPathCase() => Assert.Throws<DomainException>(() =>
        TransferManifest.Create(Plan(), new Dictionary<string, FileEvidence>(StringComparer.OrdinalIgnoreCase)
            { [Source.ToUpperInvariant()] = Evidence() }));

    [Fact]
    public void SourceOutsideApprovedRoot_IsRejected() => Assert.Throws<DomainException>(() =>
        Manifest(Plan(entries: [Entry("/storage/emulated/0-other/one.bin")]), Evidence(), "/storage/emulated/0-other/one.bin"));

    [Fact]
    public void DirectoryOnlyPlan_HasAnExplicitEmptyEvidenceSet()
    {
        TransferPlan plan = Plan(entries: [new("/storage/emulated/0/Empty",
            WindowsPathPolicy.ValidateRelativePath("Empty"), TransferEntryKind.Directory, 0)]);
        Assert.Empty(TransferManifest.Create(plan, new Dictionary<string, FileEvidence>()).SourceEvidence);
    }

    [Theory]
    [InlineData("bad\nmethod")]
    [InlineData("bad\0method")]
    public void UnsupportedEvidenceMethod_IsRejected(string method) => Assert.Throws<DomainException>(() =>
        Manifest(Plan(), new(42, new(new string('a', 64)), Observed, method)));

    [Fact]
    public void InvalidUnicode_IsNotSilentlyReplacementEncoded() => Assert.Throws<DomainException>(() =>
        Manifest(Plan(), new(42, new(new string('a', 64)), Observed, "invalid-\ud800")));

    [Fact]
    public void DefaultDigest_CannotBecomeFileEvidence() => Assert.Throws<DomainException>(() =>
        new FileEvidence(0, default, Observed, "Fixture/SHA-256"));

    [Fact]
    public void UnverifiedPolicy_CannotBecomeStrictContentManifest()
    {
        TransferPlan plan = Plan();
        TransferPlan unverified = TransferPlan.Create(plan.JobId, plan.Direction, plan.Mode,
            VerificationPolicy.ExplicitSizeOnlyUnverified, plan.Source, plan.Destination, plan.Capabilities, plan.Entries);
        Assert.Throws<DomainException>(() => Manifest(unverified, Evidence()));
    }

    private static TransferManifest Manifest(TransferPlan plan, FileEvidence evidence, string source = Source) =>
        TransferManifest.Create(plan, new Dictionary<string, FileEvidence> { [source] = evidence });

    private static FileEvidence Evidence(char value = 'a') => new(42, new(new string(value, 64)), Observed, "Fixture/SHA-256");

    private static TransferEntry Entry(string source = Source) =>
        new(source, WindowsPathPolicy.ValidateRelativePath("one.bin"), TransferEntryKind.File, 42);

    private static TransferPlan Plan(JobId? job = null, IEnumerable<TransferEntry>? entries = null) =>
        TransferPlan.Create(job ?? JobId.New(), TransferDirection.AndroidToWindows, OperationMode.Copy,
            VerificationPolicy.StrictSha256, TestData.AndroidEndpoint, TestData.WindowsEndpoint,
            TestData.StrictCapabilities, entries ?? [Entry()]);
}
