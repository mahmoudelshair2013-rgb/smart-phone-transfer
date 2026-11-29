using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace FamilySafeTransfer.Domain;

public sealed record ValidatedRelativePath
{
    internal ValidatedRelativePath(string value, string comparisonKey)
    {
        Value = value;
        ComparisonKey = comparisonKey;
    }

    public string Value { get; }

    public string ComparisonKey { get; }

    public override string ToString() => Value;
}

public static partial class WindowsPathPolicy
{
    private static readonly char[] InvalidCharacters = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];

    public static ValidatedRelativePath ValidateRelativePath(string relativePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(relativePath);
        if (Path.IsPathFullyQualified(relativePath)
            || relativePath.StartsWith("\\\\", StringComparison.Ordinal)
            || relativePath.Contains('\0'))
        {
            throw new DomainException("Destination mapping must be a safe relative Windows path.");
        }

        string normalizedSeparators = relativePath.Replace('\\', '/');
        string[] segments = normalizedSeparators.Split('/', StringSplitOptions.None);
        foreach (string segment in segments)
        {
            ValidateSegment(segment);
        }

        string normalized = string.Join(Path.DirectorySeparatorChar, segments);
        string comparisonKey = string.Join(
            '/',
            segments.Select(static segment => segment.Normalize(NormalizationForm.FormC).ToUpperInvariant()));
        return new ValidatedRelativePath(normalized, comparisonKey);
    }

    public static void ValidateSegment(string segment)
    {
        if (segment.Length is 0 or > 255 || segment is "." or "..")
        {
            throw new DomainException("Windows path segment is empty, traversing, or too long.");
        }

        if (segment.IndexOfAny(InvalidCharacters) >= 0
            || segment.Any(static character => character < 32 || char.GetUnicodeCategory(character) == UnicodeCategory.Control)
            || segment.EndsWith(' ')
            || segment.EndsWith('.'))
        {
            throw new DomainException("Windows path segment contains an unsupported character or suffix.");
        }

        if (ReservedDeviceName().IsMatch(segment))
        {
            throw new DomainException("Windows path segment is a reserved device name.");
        }
    }

    [GeneratedRegex(@"^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\..*)?$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ReservedDeviceName();
}
