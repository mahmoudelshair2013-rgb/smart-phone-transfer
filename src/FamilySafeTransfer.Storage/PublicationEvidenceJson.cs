using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;
using FamilySafeTransfer.Application;
using FamilySafeTransfer.Domain;

namespace FamilySafeTransfer.Storage;

internal static class PublicationEvidenceJson
{
    internal const int MaximumBytes = 8192;

    internal static string Encode(params FileEvidence[] files)
    {
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            writer.WriteStartArray();
            foreach (FileEvidence file in files)
            {
                PublicationEvidence.ValidateFile(file);
                writer.WriteStartArray();
                writer.WriteNumberValue(file.Length);
                writer.WriteStringValue(file.Digest.Value);
                writer.WriteStringValue(file.ObservedAtUtc.ToString("O", CultureInfo.InvariantCulture));
                writer.WriteStringValue(file.Method);
                writer.WriteEndArray();
            }
            writer.WriteEndArray();
        }
        if (buffer.WrittenCount > MaximumBytes) throw new DomainException("Publication evidence exceeds its bounded schema.");
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    internal static FileEvidence[] Decode(string json, int count)
    {
        using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 3 });
        JsonElement root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != count)
            throw new DomainException("Publication evidence has incomplete or extra observations.");
        FileEvidence[] files = new FileEvidence[count];
        int index = 0;
        foreach (JsonElement record in root.EnumerateArray())
        {
            if (record.ValueKind != JsonValueKind.Array || record.GetArrayLength() != 4
                || !record[0].TryGetInt64(out long length) || record[1].ValueKind != JsonValueKind.String
                || record[2].ValueKind != JsonValueKind.String || record[3].ValueKind != JsonValueKind.String)
                throw new DomainException("Publication evidence has invalid fields.");
            string sha = record[1].GetString()!;
            string timestamp = record[2].GetString()!;
            string method = record[3].GetString()!;
            if (sha.Length != 64 || method.Length > TransferManifest.MaximumEvidenceMethodLength)
                throw new DomainException("Publication evidence field exceeds its supported bound.");
            files[index++] = new(length, new(sha), ParseTimestamp(timestamp), method);
            PublicationEvidence.ValidateFile(files[index - 1]);
        }
        if (!string.Equals(Encode(files), json, StringComparison.Ordinal))
            throw new DomainException("Publication evidence is not in its canonical schema form.");
        return files;
    }

    internal static DateTimeOffset ParseTimestamp(string value)
    {
        if (!DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind,
            out DateTimeOffset parsed) || parsed.Offset != TimeSpan.Zero)
            throw new DomainException("Publication timestamp is not a canonical UTC observation.");
        return parsed;
    }
}
