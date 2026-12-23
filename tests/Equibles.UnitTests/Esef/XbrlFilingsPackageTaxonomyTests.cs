using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using Equibles.Integrations.XbrlFilings;
using Equibles.UnitTests.EquityMarkets;
using FluentAssertions;

namespace Equibles.UnitTests.Esef;

public class XbrlFilingsPackageTaxonomyTests
{
    private static readonly Uri PackageUrl = new(
        "https://filings.xbrl.org/969500XXRPGD7HCAFA90/2025-12-31/ESEF/FR/0/Legrand-2025-12-31-1-FR.zip"
    );

    // Legrand's package holds a 91 MB report beside a few kilobytes of taxonomy; only the taxonomy is read.
    [Fact]
    public async Task GetPackageTaxonomy_ReadsOnlyTheTaxonomyFilesByRange()
    {
        var taxonomy = TaxonomyFiles();
        var package = Package(taxonomy);
        var handler = new RangeHandler(package);
        var client = new XbrlFilingsClient(new HttpClient(handler))
        {
            Pace = new CountingRateLimiter(),
        };

        var files = await client.GetPackageTaxonomy(PackageUrl, CancellationToken.None);

        files.Keys.Should().BeEquivalentTo(taxonomy.Keys);
        files.Should().OnlyContain(file => file.Value.SequenceEqual(taxonomy[file.Key]));
        handler.Requests.Should().OnlyContain(range => range != null);
        handler.BytesServed.Should().BeLessThan(package.Length / 4);
    }

    // Each request costs seconds on the host, so adjacent taxonomy files share one read after the tail.
    [Fact]
    public async Task GetPackageTaxonomy_AdjacentFiles_AreReadWithOneRangeAfterTheTail()
    {
        var taxonomy = TaxonomyFiles();
        var handler = new RangeHandler(Package(taxonomy));
        var client = new XbrlFilingsClient(new HttpClient(handler))
        {
            Pace = new CountingRateLimiter(),
        };

        var files = await client.GetPackageTaxonomy(PackageUrl, CancellationToken.None);

        files.Should().OnlyContain(file => file.Value.SequenceEqual(taxonomy[file.Key]));
        files.Should().HaveCount(taxonomy.Count);
        handler.Requests.Where(range => range.From != null).Should().ContainSingle();
    }

    // A file more than a megabyte past its neighbour is not worth reading the bytes between, so it has its own read.
    [Fact]
    public async Task GetPackageTaxonomy_FarApartFiles_GetTheirOwnRange()
    {
        var taxonomy = TaxonomyFiles();
        var handler = new RangeHandler(Package(taxonomy, gap: 1_500_000));
        var client = new XbrlFilingsClient(new HttpClient(handler))
        {
            Pace = new CountingRateLimiter(),
        };

        var files = await client.GetPackageTaxonomy(PackageUrl, CancellationToken.None);

        files.Should().OnlyContain(file => file.Value.SequenceEqual(taxonomy[file.Key]));
        files.Should().HaveCount(taxonomy.Count);
        handler.Requests.Where(range => range.From != null).Should().HaveCount(2);
        handler.BytesServed.Should().BeLessThan(1_000_000);
    }

    // A host that ignores the range would send the whole report, so its answer is refused before the body is read.
    [Fact]
    public async Task GetPackageTaxonomy_HostWithoutRanges_IsRefused()
    {
        var package = Package(TaxonomyFiles());
        var client = new XbrlFilingsClient(
            new HttpClient(new RangeHandler(package, honourRanges: false))
        )
        {
            Pace = new CountingRateLimiter(),
        };

        var read = () => client.GetPackageTaxonomy(PackageUrl, CancellationToken.None);

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    // A package's directory is its own claim; an entry it places past the end is refused, not read as a short range.
    [Fact]
    public async Task GetPackageTaxonomy_EntryPastTheEnd_IsRefused()
    {
        var package = Package(TaxonomyFiles());
        for (var at = 0; at + 46 <= package.Length; at++)
        {
            if (BitConverter.ToUInt32(package, at) == 0x02014b50)
                BitConverter.GetBytes(0x7FFFFFF0u).CopyTo(package, at + 42);
        }
        var client = new XbrlFilingsClient(new HttpClient(new RangeHandler(package)))
        {
            Pace = new CountingRateLimiter(),
        };

        var read = () => client.GetPackageTaxonomy(PackageUrl, CancellationToken.None);

        await read.Should().ThrowAsync<InvalidDataException>();
    }

    private static Dictionary<string, byte[]> TaxonomyFiles()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Esef",
            "legrand-2025-taxonomy"
        );
        return Directory
            .EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(
                file => Path.GetRelativePath(root, file).Replace('\\', '/'),
                File.ReadAllBytes
            );
    }

    // With a gap, an incompressible entry of that size sits after the first taxonomy file.
    private static byte[] Package(Dictionary<string, byte[]> taxonomy, int gap = 0)
    {
        using var output = new MemoryStream();
        using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true))
        {
            var report = new byte[400_000];
            new Random(5).NextBytes(report);
            using (
                var stream = zip.CreateEntry(
                        "Legrand-2025-12-31-1-FR/reports/Legrand-2025-12-31-1-FR.xhtml",
                        CompressionLevel.NoCompression
                    )
                    .Open()
            )
                stream.Write(report);
            var first = true;
            foreach (var (path, bytes) in taxonomy)
            {
                using (var stream = zip.CreateEntry(path, CompressionLevel.Optimal).Open())
                    stream.Write(bytes);
                if (first && gap > 0)
                {
                    var filler = new byte[gap];
                    new Random(7).NextBytes(filler);
                    using var stream = zip.CreateEntry(
                            "filler/report.bin",
                            CompressionLevel.NoCompression
                        )
                        .Open();
                    stream.Write(filler);
                }
                first = false;
            }
        }
        return output.ToArray();
    }

    private sealed class RangeHandler(byte[] file, bool honourRanges = true) : HttpMessageHandler
    {
        public List<RangeItemHeaderValue> Requests { get; } = [];
        public long BytesServed { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken
        )
        {
            var range = request.Headers.Range?.Ranges.Single();
            Requests.Add(range);
            if (!honourRanges || range == null)
            {
                BytesServed += file.Length;
                return Task.FromResult(
                    new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new ByteArrayContent(file),
                    }
                );
            }
            var from = range.From ?? file.Length - range.To!.Value;
            var to =
                range.From == null ? file.Length - 1 : Math.Min(range.To!.Value, file.Length - 1);
            from = Math.Max(0, from);
            var body = file.AsSpan((int)from, (int)(to - from + 1)).ToArray();
            BytesServed += body.Length;
            var content = new ByteArrayContent(body);
            content.Headers.ContentRange = new ContentRangeHeaderValue(from, to, file.Length);
            return Task.FromResult(
                new HttpResponseMessage(HttpStatusCode.PartialContent)
                {
                    RequestMessage = request,
                    Content = content,
                }
            );
        }
    }
}
