using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Application;

public enum NamedDestinationProbeRefusal
{
    ObservationUnconfirmed = 1,
    AtomicPublicationUnavailable = 2,
}

/// <summary>A fixed diagnostic about a failed destination probe, not a receipt or recovery authority.</summary>
public sealed class NamedDestinationProbeRefusalException : IOException
{
    public const string UnconfirmedCode = "ANDROID_NAMED_PROBE_RESULT_UNCONFIRMED";
    public const string AtomicUnavailableCode = "ANDROID_ATOMIC_PUBLICATION_UNAVAILABLE";

    public NamedDestinationProbeRefusalException(NamedDestinationProbeRefusal refusal)
        : base(refusal switch
        {
            NamedDestinationProbeRefusal.ObservationUnconfirmed => UnconfirmedCode,
            NamedDestinationProbeRefusal.AtomicPublicationUnavailable => AtomicUnavailableCode,
            _ => throw new ArgumentOutOfRangeException(nameof(refusal)),
        }) => Refusal = refusal;

    public NamedDestinationProbeRefusal Refusal { get; }
    internal string EvidenceCode => Message; // Constructed only from the fixed table above.

    internal bool Matches(JobActionRequest request) => request.Kind == JobActionKind.NamedProbePreflight
        && (Refusal == NamedDestinationProbeRefusal.ObservationUnconfirmed
            || request.Manifest.Plan.AndroidPublicationPolicy == AndroidPublicationPolicy.AtomicNoReplace);
}
