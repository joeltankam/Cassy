using System.Buffers;
using System.Text;
using System.Text.Json;

namespace Cassy.Internal;

internal static class JsonBodyFilter
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsJson(string? contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return false;
        var separator = contentType.IndexOf(';');
        var type = contentType.AsSpan(0, separator < 0 ? contentType.Length : separator).Trim();
        return type.EndsWith("/json", StringComparison.OrdinalIgnoreCase) ||
            type.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
    }

    // Only copy spans around replaced values. Preserve duplicate keys, numeric
    // representations and formatting of all other properties.
    public static (string? Text, bool Redacted, bool Synthetic) Filter(ReadOnlySpan<byte> data, CassyCaptureOptions options, bool isRequest)
    {
        try
        {
            var reader = new Utf8JsonReader(data);
            ArrayBufferWriter<byte>? output = null;
            var offset = 0;
            var maxBytes = isRequest ? options.MaxBodySizeBytes : options.MaxResponseBodySizeBytes;
            var redacted = false;
            var synthetic = false;
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName) continue;
                var name = reader.GetString()!;
                var denied = options.JsonPropertyDenyList.Contains(name, StringComparer.OrdinalIgnoreCase);
                if (!options.JsonPropertySubstitutions.TryGetValue(name, out var replacement) && !denied) continue;

                if (!reader.Read()) return (null, true, false);
                var start = (int)reader.TokenStartIndex;
                reader.Skip();
                output ??= new ArrayBufferWriter<byte>();
                output.Write(data[offset..start]);
                if (isRequest && !denied && replacement is not null)
                {
                    if (replacement.Length > maxBytes - output.WrittenCount) return (null, true, false);
                    var encoded = JsonSerializer.SerializeToUtf8Bytes(replacement);
                    if (encoded.Length > maxBytes - output.WrittenCount) return (null, true, false);
                    output.Write(encoded);
                    synthetic = true;
                }
                else
                {
                    output.Write("null"u8);
                    redacted = true;
                }
                if (output.WrittenCount > maxBytes) return (null, true, false);
                offset = (int)reader.BytesConsumed;
            }

            if (output is null) return (StrictUtf8.GetString(data), false, false);
            if (data.Length - offset > maxBytes - output.WrittenCount) return (null, true, false);
            output.Write(data[offset..]);
            return (StrictUtf8.GetString(output.WrittenSpan), redacted, synthetic);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // Never store the original body or log parser details on failure.
            return (null, true, false);
        }
    }
}
