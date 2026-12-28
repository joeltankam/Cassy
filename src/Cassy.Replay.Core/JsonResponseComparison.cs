using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cassy.Replay;

internal sealed class JsonResponseComparison(IEnumerable<string> ignoreFields)
{
    private const int MaxBytes = 1_048_576;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly HashSet<string> _ignored = new(ignoreFields, StringComparer.Ordinal);

    public ReadOnlyMemory<byte>? ReadBaseline(RecordedBody? body)
    {
        if (body is not { Text: { } text, Redacted: false, Truncated: false } || text.Length > MaxBytes)
        {
            return null;
        }

        try
        {
            return StrictUtf8.GetByteCount(text) <= MaxBytes ? Normalize(StrictUtf8.GetBytes(text)) : null;
        }
        catch (EncoderFallbackException)
        {
            return null;
        }
    }

    public async Task<string?> CompareAsync(
        ReadOnlyMemory<byte> baseline, HttpContent content, TimeSpan timeout, CancellationToken cancellationToken)
    {
        const string tooLarge = "JSON response exceeds 1 MiB.";
        if (content.Headers.ContentLength > MaxBytes)
        {
            return tooLarge;
        }

        // ResponseHeadersRead ends HttpClient's timeout at the headers. Bound the body read separately.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            var stream = await content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);
            var buffer = new ArrayBufferWriter<byte>();
            while (buffer.WrittenCount <= MaxBytes)
            {
                var destination = buffer.GetMemory(8192);
                var count = await stream.ReadAsync(destination[..Math.Min(destination.Length, MaxBytes + 1 - buffer.WrittenCount)], limit.Token)
                    .ConfigureAwait(false);
                if (count == 0)
                {
                    var actual = Normalize(buffer.WrittenMemory);
                    if (actual is null) return "Invalid JSON response.";
                    return baseline.Span.SequenceEqual(actual.Value.Span) ? null : "JSON response differs from the recording.";
                }

                buffer.Advance(count);
            }

            return tooLarge;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return "JSON response read timed out.";
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            return "Could not read JSON response.";
        }
    }

    private ReadOnlyMemory<byte>? Normalize(ReadOnlyMemory<byte> bytes)
    {
        try
        {
            StrictUtf8.GetCharCount(bytes.Span);
            using var document = JsonDocument.Parse(bytes);
            var output = new ArrayBufferWriter<byte>();
            using var writer = new Utf8JsonWriter(output);
            WriteValue(writer, document.RootElement);
            writer.Flush();
            return output.WrittenMemory;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or DecoderFallbackException)
        {
            // Parser messages and property names may contain sensitive response data.
            return null;
        }
    }

    private void WriteValue(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string? previous = null;
                foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    var name = property.Name;
                    if (name == previous) throw new JsonException();
                    previous = name;
                    if (_ignored.Contains(name)) continue;
                    writer.WritePropertyName(name);
                    WriteValue(writer, property.Value);
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                {
                    WriteValue(writer, item);
                }
                writer.WriteEndArray();
                break;
            case JsonValueKind.Number:
                writer.WriteRawValue(NormalizeNumber(element.GetRawText()), skipInputValidation: true);
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    // Compare decimal digits exactly, even beyond the precision of double or decimal.
    private static string NormalizeNumber(string value)
    {
        var index = value.AsSpan().IndexOfAny('e', 'E');
        var exponent = 0;
        if (index >= 0)
        {
            if (!int.TryParse(value.AsSpan(index + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out exponent))
                throw new JsonException();
            value = value[..index];
        }

        var point = value.IndexOf('.');
        var fraction = point < 0 ? 0 : value.Length - point - 1;
        var digits = value.TrimStart('-').Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return "0";
        var significant = digits.TrimEnd('0');
        var scale = (long)exponent - fraction + digits.Length - significant.Length;
        return FormattableString.Invariant($"{(value[0] == '-' ? "-" : "")}{significant}e{scale}");
    }
}
