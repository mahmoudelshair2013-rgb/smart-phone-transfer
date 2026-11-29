namespace FamilySafeTransfer.Domain;

public readonly record struct JobId
{
    public JobId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new DomainException("A job identifier cannot be empty.");
        }

        Value = value;
    }

    public Guid Value { get; }

    public static JobId New() => new(Guid.NewGuid());

    public override string ToString() => Value.ToString("N");
}

public sealed record DeviceIdentity
{
    public DeviceIdentity(string serial, string transportId, string model, string? androidVersion = null)
    {
        Serial = RequireValue(serial, nameof(serial), 256);
        TransportId = RequireValue(transportId, nameof(transportId), 128);
        Model = RequireValue(model, nameof(model), 256);
        AndroidVersion = string.IsNullOrWhiteSpace(androidVersion) ? null : androidVersion.Trim();
    }

    public string Serial { get; }

    public string TransportId { get; }

    public string Model { get; }

    public string? AndroidVersion { get; }

    public string MaskedSerial
    {
        get
        {
            const int visibleCharacters = 4;
            return Serial.Length <= visibleCharacters
                ? new string('•', Serial.Length)
                : $"••••{Serial[^visibleCharacters..]}";
        }
    }

    private static string RequireValue(string value, string parameterName, int maximumLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        string trimmed = value.Trim();
        if (trimmed.Length is 0 || trimmed.Length > maximumLength || trimmed.Any(char.IsControl))
        {
            throw new DomainException($"{parameterName} is invalid.");
        }

        return trimmed;
    }
}

