using System.Collections.ObjectModel;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Adb;

public enum AdbDeviceState
{
    Authorized = 1,
    Unauthorized = 2,
    Offline = 3,
    Unknown = 4,
}

public sealed record AdbDeviceDescriptor(
    string Serial,
    AdbDeviceState State,
    string? Product,
    string? Model,
    string? Device,
    string? TransportId,
    bool IsUsbEligible)
{
    public string MaskedSerial
    {
        get
        {
            const int visibleCharacters = 4;
            return Serial.Length <= visibleCharacters
                ? new string('\u2022', Serial.Length)
                : $"••••{Serial[^visibleCharacters..]}";
        }
    }

    public DeviceIdentity CreateBoundIdentity()
    {
        if (State != AdbDeviceState.Authorized || !IsUsbEligible || string.IsNullOrWhiteSpace(TransportId))
        {
            throw new InvalidOperationException("The device is not an authorized, unambiguous USB target.");
        }

        return new DeviceIdentity(
            Serial,
            TransportId,
            string.IsNullOrWhiteSpace(Model) ? "Android device" : Model);
    }
}

public static class AdbDeviceListParser
{
    private const int MaximumOutputCharacters = 1_048_576;
    private const int MaximumLineCharacters = 4096;
    private const int MaximumDevices = 32;

    public static IReadOnlyList<AdbDeviceDescriptor> Parse(string output)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (output.Length > MaximumOutputCharacters || output.IndexOf('\0') >= 0)
        {
            throw new InvalidDataException("ADB device output violates structural bounds.");
        }

        using StringReader reader = new(output);
        string? header = reader.ReadLine();
        if (!string.Equals(header?.TrimEnd('\r'), "List of devices attached", StringComparison.Ordinal))
        {
            throw new InvalidDataException("ADB device output is missing its expected header.");
        }

        List<AdbDeviceDescriptor> devices = [];
        HashSet<string> serials = new(StringComparer.Ordinal);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            line = line.TrimEnd('\r');
            if (line.Length == 0)
            {
                continue;
            }

            if (line.Length > MaximumLineCharacters || devices.Count >= MaximumDevices)
            {
                throw new InvalidDataException("ADB device output exceeds reviewed record bounds.");
            }

            if (line.Any(static character =>
                    (char.IsControl(character) && character != '\t')
                    || (char.IsWhiteSpace(character) && character is not (' ' or '\t'))))
            {
                throw new InvalidDataException("ADB device output contains unsupported framing characters.");
            }

            int separator = line.IndexOfAny([' ', '\t']);
            if (separator <= 0)
            {
                throw new InvalidDataException("ADB device output contains an unframed record.");
            }

            int fieldsStart = separator;
            while (fieldsStart < line.Length && line[fieldsStart] is ' ' or '\t')
            {
                fieldsStart++;
            }

            if (fieldsStart == line.Length)
            {
                throw new InvalidDataException("ADB device output is missing device state.");
            }

            string serial = line[..separator];
            if (!IsSafeToken(serial, 256) || !serials.Add(serial))
            {
                throw new InvalidDataException("ADB device output contains an invalid or duplicate serial.");
            }

            string[] fields = line[fieldsStart..].Split(
                [' ', '\t'],
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (fields.Length == 0)
            {
                throw new InvalidDataException("ADB device output is missing device state.");
            }

            Dictionary<string, string> properties = new(StringComparer.Ordinal);
            foreach (string field in fields.Skip(1))
            {
                int colon = field.IndexOf(':');
                if (colon <= 0 || colon == field.Length - 1)
                {
                    continue;
                }

                string key = field[..colon];
                string value = field[(colon + 1)..];
                if (!IsSafeToken(key, 64)
                    || !IsSafeToken(value, 512)
                    || !properties.TryAdd(key, value))
                {
                    throw new InvalidDataException("ADB device output contains invalid device metadata.");
                }
            }

            bool emulatorTarget = serial.StartsWith("emulator-", StringComparison.OrdinalIgnoreCase);
            bool explicitUsbTransport = properties.ContainsKey("usb");
            bool networkShapedTarget = serial.Contains(':', StringComparison.Ordinal);
            bool usbEligible = !emulatorTarget && (explicitUsbTransport || !networkShapedTarget);
            devices.Add(new AdbDeviceDescriptor(
                serial,
                ParseState(fields[0]),
                ReadProperty(properties, "product"),
                ReadProperty(properties, "model")?.Replace('_', ' '),
                ReadProperty(properties, "device"),
                ReadProperty(properties, "transport_id"),
                usbEligible));
        }

        return new ReadOnlyCollection<AdbDeviceDescriptor>(devices);
    }

    private static AdbDeviceState ParseState(string state) => state switch
    {
        "device" => AdbDeviceState.Authorized,
        "unauthorized" => AdbDeviceState.Unauthorized,
        "offline" => AdbDeviceState.Offline,
        _ => AdbDeviceState.Unknown,
    };

    private static bool IsSafeToken(string value, int maximumLength) =>
        value.Length is > 0
        && value.Length <= maximumLength
        && !value.Any(char.IsControl)
        && !value.Any(char.IsWhiteSpace);

    private static string? ReadProperty(IReadOnlyDictionary<string, string> properties, string name) =>
        properties.TryGetValue(name, out string? value) ? value : null;
}

public sealed record AdbDiscoveryResult(
    AdbExecutionResult Execution,
    IReadOnlyList<AdbDeviceDescriptor> Devices,
    string EvidenceCode)
{
    public bool IsSuccess => Execution.IsSuccess;
}

public sealed class AdbDeviceDiscoveryService
{
    private readonly AdbProcessRunner _runner;

    public AdbDeviceDiscoveryService(AdbProcessRunner runner)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
    }

    public async ValueTask<AdbDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken)
    {
        AdbExecutionResult execution = await _runner.ExecuteAsync(
            AdbInvocation.ListUsbDevices(),
            cancellationToken).ConfigureAwait(false);
        if (!execution.IsSuccess)
        {
            return new AdbDiscoveryResult(execution, [], execution.EvidenceCode);
        }

        IReadOnlyList<AdbDeviceDescriptor> devices;
        try
        {
            devices = AdbDeviceListParser.Parse(execution.StandardOutput);
        }
        catch (InvalidDataException)
        {
            return new AdbDiscoveryResult(execution, [], "ADB_DEVICE_LIST_INVALID");
        }

        return new AdbDiscoveryResult(execution, devices, "ADB_DEVICE_LIST_VALID");
    }
}
