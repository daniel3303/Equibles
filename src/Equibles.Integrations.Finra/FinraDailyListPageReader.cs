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
        if (schema != "1")
            throw new InvalidDataException(
                "FINRA Daily List returned an unsupported data-version."
            );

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

        var id = Integer(row, FinraDailyListRecord.KeyField);
        var oldSymbol = Text(row, "oldSymbolCode");
        var newSymbol = Text(row, "newSymbolCode");
        if (
            id is null or <= 0
            || (string.IsNullOrWhiteSpace(oldSymbol) && string.IsNullOrWhiteSpace(newSymbol))
        )
            throw new InvalidDataException(
                "FINRA Daily List record lacks an unambiguous key or symbol."
            );

        var timestamp = LocalDateTime(row, "dailyListDatetime");
        var exDate = LocalDateTime(row, "exDate");
        if (timestamp.Text is null)
            throw new InvalidDataException("FINRA Daily List record lacks dailyListDatetime.");

        return new FinraDailyListRecord
        {
            OtcDailyListId = id.Value.ToString(CultureInfo.InvariantCulture),
            DividendMasterId = Integer(row, "dividendMasterID")
                ?.ToString(CultureInfo.InvariantCulture),
            DailyListDatetime = timestamp.Text,
            CalendarDay = Date(row, "calendarDay"),
            ExDate = exDate.Date,
            ExDateText = exDate.Text,
            EventCode = Text(row, "dailyListEventCode"),
            Reason = Text(row, "dailyListReasonDescription"),
            OldSymbol = oldSymbol,
            NewSymbol = newSymbol,
            OldMarket = Text(row, "oldMarketCategoryCode"),
            NewMarket = Text(row, "newMarketCategoryCode"),
            OldClass = Text(row, "oldClassText"),
            NewClass = Text(row, "newClassText"),
            AddFlag = Text(row, "securityAddFlag"),
            DeleteFlag = Text(row, "securityDeleteFlag"),
            ChangeSymbolFlag = Text(row, "changeSymbolFlag"),
            ForwardRate = Text(row, "forwardSplitRate"),
            ReverseRate = Text(row, "reverseSplitRate"),
            OldAdrRate = Text(row, "oldADROrdinaryShareRate"),
            NewAdrRate = Text(row, "newADROrdnyShareRate"),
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

    private static long? Integer(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        return value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");
    }

    private static string Text(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out var value) || value.ValueKind == JsonValueKind.Null)
            return null;

        return value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");
    }

    private static DateOnly Date(JsonElement row, string name) =>
        DateOnly.TryParseExact(
            Text(row, name),
            "yyyy-MM-dd",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var date
        )
            ? date
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");

    private static (string Text, DateOnly? Date) LocalDateTime(JsonElement row, string name)
    {
        var text = Text(row, name);
        if (text is null)
            return default;

        // The source omits an offset. Keep its exact spelling and use only the calendar
        // component for a business date. In particular, exDate can include a nonzero time.
        return DateTime.TryParseExact(
            text,
            "yyyy-MM-dd HH:mm:ss.f",
            CultureInfo.InvariantCulture,
            DateTimeStyles.None,
            out var local
        )
            ? (text, DateOnly.FromDateTime(local))
            : throw new InvalidDataException($"FINRA Daily List returned invalid {name}.");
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
