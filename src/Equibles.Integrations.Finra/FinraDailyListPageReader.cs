using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Equibles.Integrations.Finra.Models;

namespace Equibles.Integrations.Finra;

internal static class FinraDailyListPageReader
{
    public static async Task<FinraDailyListPage> Read(
        HttpResponseMessage response,
        CancellationToken cancellationToken
    )
    {
        var offset = ReadCount(response, "record-offset");
        var total = ReadCount(response, "record-total");
        var schema = ReadHeader(response, "data-version");
        try
        {
            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var json = await JsonDocument.ParseAsync(
                stream,
                cancellationToken: cancellationToken
            );
            if (json.RootElement.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("FINRA Daily List did not return a record array.");

            var records = new List<FinraDailyListRecord>();
            foreach (var row in json.RootElement.EnumerateArray())
            {
                cancellationToken.ThrowIfCancellationRequested();
                records.Add(ReadRecord(row));
            }

            return new FinraDailyListPage(offset, total, schema, response.Headers.Date, records);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException("FINRA Daily List returned invalid JSON.", ex);
        }
    }

    private static FinraDailyListRecord ReadRecord(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("FINRA Daily List contains a non-object record.");

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
            WriteCanonical(writer, row);

        var id = Scalar(row, "otcDailyListId");
        var oldSymbol = Text(row, "oldSymbol");
        var newSymbol = Text(row, "newSymbol");
        if (
            !long.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var key)
            || key <= 0
            || key.ToString(CultureInfo.InvariantCulture) != id
            || (string.IsNullOrWhiteSpace(oldSymbol) && string.IsNullOrWhiteSpace(newSymbol))
        )
            throw new InvalidDataException(
                "FINRA Daily List record lacks an unambiguous key or symbol."
            );

        return new FinraDailyListRecord
        {
            OtcDailyListId = id,
            DividendMasterId = Scalar(row, "dividendMasterID"),
            PublishedAt = Instant(row, "publishedAt"),
            CalendarDay =
                Date(row, "calendarDay")
                ?? throw new InvalidDataException("FINRA Daily List record lacks calendarDay."),
            ExDate = Date(row, "exDate"),
            EventCode = Text(row, "eventCode"),
            Reason = Text(row, "reason"),
            OldSymbol = oldSymbol,
            NewSymbol = newSymbol,
            OldMarket = Text(row, "oldMarket"),
            NewMarket = Text(row, "newMarket"),
            OldClass = Text(row, "oldClass"),
            NewClass = Text(row, "newClass"),
            AddFlag = Scalar(row, "addFlag"),
            DeleteFlag = Scalar(row, "deleteFlag"),
            ChangeSymbolFlag = Scalar(row, "changeSymbolFlag"),
            ForwardRate = Scalar(row, "forwardRate"),
            ReverseRate = Scalar(row, "reverseRate"),
            OldAdrRate = Scalar(row, "oldAdrRate"),
            NewAdrRate = Scalar(row, "newAdrRate"),
            PayloadJson = row.GetRawText(),
            PayloadDigest = Convert.ToHexString(
                SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))
            ),
        };
    }

    private static int ReadCount(HttpResponseMessage response, string name) =>
        int.TryParse(
            ReadHeader(response, name),
            NumberStyles.None,
            CultureInfo.InvariantCulture,
            out var count
        )
            ? count
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");

    private static string ReadHeader(HttpResponseMessage response, string name)
    {
        var values = response.Headers.TryGetValues(name, out var header) ? header.ToArray() : [];
        return values is [var value] && !string.IsNullOrWhiteSpace(value)
            ? value
            : throw new InvalidDataException($"FINRA Daily List requires one {name} header.");
    }

    private static string Scalar(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
            _ => throw new InvalidDataException($"FINRA Daily List returned invalid {name}."),
        };
    }

    private static string Text(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");
    }

    private static DateOnly? Date(JsonElement row, string name)
    {
        var value = Text(row, name);
        if (value is null)
            return null;

        return DateOnly.TryParseExact(
            value,
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");
    }

    private static DateTimeOffset? Instant(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        // A zone-less source time cannot be treated as an instant.
        var text = value.ValueKind == JsonValueKind.String ? value.GetString() : "";
        if (
            !(text.EndsWith('Z') || (text.Length >= 6 && text[^6] is '+' or '-'))
            || !value.TryGetDateTimeOffset(out var instant)
        )
            throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");

        return instant.ToUniversalTime();
    }

    private static void WriteCanonical(Utf8JsonWriter writer, JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                string previous = null;
                foreach (
                    var property in value
                        .EnumerateObject()
                        .OrderBy(item => item.Name, StringComparer.Ordinal)
                )
                {
                    if (string.Equals(previous, property.Name, StringComparison.Ordinal))
                        throw new InvalidDataException(
                            "FINRA Daily List returned a duplicate JSON member."
                        );

                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                    previous = property.Name;
                }
                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in value.EnumerateArray())
                    WriteCanonical(writer, item);
                writer.WriteEndArray();
                break;
            default:
                value.WriteTo(writer);
                break;
        }
    }
}
