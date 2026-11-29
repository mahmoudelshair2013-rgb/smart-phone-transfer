using System.Text;

namespace FamilySafeTransfer.Domain;

public sealed record CanonicalAndroidPath
{
    private const string CanonicalRoot = "/storage/emulated/0";
    private const string AliasRoot = "/sdcard";

    private CanonicalAndroidPath(string original, string canonical)
    {
        Original = original;
        Canonical = canonical;
    }

    public string Original { get; }

    public string Canonical { get; }

    public static CanonicalAndroidPath Parse(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        if (value[0] != '/' || value.Contains('\\'))
        {
            throw new DomainException("Android paths must be absolute POSIX paths.");
        }

        if (!IsTextSafe(value))
        {
            throw new DomainException("Android path contains an unsupported control character.");
        }

        string trimmed = value.Length > 1 ? value.TrimEnd('/') : value;
        string canonical = trimmed switch
        {
            AliasRoot => CanonicalRoot,
            _ when trimmed.StartsWith(AliasRoot + '/', StringComparison.Ordinal) => CanonicalRoot + trimmed[AliasRoot.Length..],
            CanonicalRoot => CanonicalRoot,
            _ when trimmed.StartsWith(CanonicalRoot + '/', StringComparison.Ordinal) => trimmed,
            _ => throw new DomainException("Android path is outside the supported shared-storage root."),
        };

        string[] segments = canonical.Split('/', StringSplitOptions.None);
        foreach (string segment in segments.Skip(1))
        {
            ValidateSegment(segment);
        }

        return new CanonicalAndroidPath(value, canonical);
    }

    public bool Contains(CanonicalAndroidPath candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        return string.Equals(Canonical, candidate.Canonical, StringComparison.Ordinal)
            || candidate.Canonical.StartsWith(Canonical + '/', StringComparison.Ordinal);
    }

    private static bool IsTextSafe(string value)
    {
        foreach (char character in value)
        {
            if (character is '\0' or '\r' or '\n' || char.IsControl(character))
            {
                return false;
            }
        }

        return true;
    }

    private static void ValidateSegment(string segment)
    {
        if (segment.Length is 0 || segment is "." or "..")
        {
            throw new DomainException("Android path contains an empty or traversing segment.");
        }

        if (Encoding.UTF8.GetByteCount(segment) > 255)
        {
            throw new DomainException("Android path segment exceeds the supported UTF-8 byte limit.");
        }
    }
}
