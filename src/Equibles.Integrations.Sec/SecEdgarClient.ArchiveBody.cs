using System.Buffers;
using System.IO;
using System.IO.Compression;
using Equibles.Integrations.Sec.Models;
using static Equibles.Integrations.Sec.Models.SecArchiveCheckpoint;

namespace Equibles.Integrations.Sec;

public partial class SecEdgarClient
{
    private sealed record ArchiveBody(
        byte[] Content,
        long RequiredBytes = 0,
        ResolutionReason? Resolution = null
    );

    private static async Task<ArchiveBody> ReadBoundedArchiveBody(
        HttpResponseMessage response,
        SecArchiveBudget budget,
        Action<long, long> recordRead,
        CancellationToken token,
        bool prefixOnly = false
    )
    {
        var encodings = response
            .Content.Headers.ContentEncoding.Select(encoding => encoding.Trim().ToLowerInvariant())
            .Where(encoding => encoding != "identity")
            .ToArray();
        if (encodings.Length > 1)
            throw new InvalidDataException("Multiple SEC document encodings are unsupported");

        var encoding = encodings.SingleOrDefault();
        var wireLength =
            response.Headers.TransferEncoding.Count == 0
                ? response.Content.Headers.ContentLength
                : null;
        var identityLength = encoding == null ? wireLength : null;
        if (!prefixOnly && identityLength > budget.MaxDocumentBytes)
            return new(null, identityLength.Value, ResolutionReason.IdentityLengthOversize);
        if (!prefixOnly && identityLength > budget.RemainingBytes)
        {
            recordRead?.Invoke(0, identityLength.Value);
            return new(null, identityLength.Value);
        }

        await using var wire = await response.Content.ReadAsStreamAsync(token);
        var gzip = encoding is "gzip" or "x-gzip";
        await using var encoded = encoding == null ? null : new SecArchiveEncodedInput(wire, gzip);
        await using var decoded = encoding switch
        {
            null => null,
            "gzip" or "x-gzip" => new GZipStream(encoded, CompressionMode.Decompress),
            "deflate" => await OpenArchiveDeflate(encoded, token),
            "br" => new BrotliStream(encoded, CompressionMode.Decompress),
            _ => throw new InvalidDataException($"Unsupported SEC document encoding: {encoding}"),
        };
        var body = decoded ?? wire;

        using var content = new MemoryStream();
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        long observed = 0;
        long required = 0;
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (
                    observed == identityLength
                    || (
                        prefixOnly
                        && (observed == budget.MaxDocumentBytes || budget.RemainingBytes == 0)
                    )
                )
                    return new(content.ToArray());
                if (budget.RemainingBytes == 0)
                {
                    // Unknown-length bodies need room for one more read to prove EOF.
                    required = observed + 1;
                    return new(null, required);
                }

                var ceiling =
                    prefixOnly
                        ? Math.Min(identityLength ?? long.MaxValue, budget.MaxDocumentBytes)
                        : identityLength ?? (long)budget.MaxDocumentBytes + 1;
                var allowance = ceiling - observed;
                var count = (int)Math.Min(
                    buffer.Length,
                    Math.Min(allowance, budget.RemainingBytes)
                );
                int read;
                try
                {
                    read = await body.ReadAsync(buffer.AsMemory(0, count), token);
                }
                catch when (decoded != null)
                {
                    // A decoder can modify the buffer before throwing without reporting a count.
                    budget.Withhold(count);
                    throw;
                }
                budget.Charge(read);
                observed += read;
                if (observed > budget.MaxDocumentBytes)
                    return new(null, observed, ResolutionReason.DecodedOversize);
                if (read == 0)
                {
                    if (prefixOnly)
                        return new(content.ToArray());
                    if (
                        identityLength.HasValue
                        || (
                            encoded != null
                            && wireLength.HasValue
                            && encoded.BytesRead != wireLength.Value
                        )
                    )
                        throw new InvalidDataException(
                            "SEC returned a truncated submission document"
                        );

                    if (gzip)
                        encoded.ValidateGzip(content.GetBuffer().AsSpan(0, (int)observed));
                    return new(content.ToArray());
                }

                content.Write(buffer, 0, read);
            }
        }
        finally
        {
            if (observed != 0 || required != 0)
                recordRead?.Invoke(observed, Math.Max(observed, required));
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task<Stream> OpenArchiveDeflate(
        SecArchiveEncodedInput input,
        CancellationToken token
    )
    {
        var hasZlibHeader = await input.PrefetchZlibHeader(token);
        return hasZlibHeader
            ? new ZLibStream(input, CompressionMode.Decompress)
            : new DeflateStream(input, CompressionMode.Decompress);
    }
}
