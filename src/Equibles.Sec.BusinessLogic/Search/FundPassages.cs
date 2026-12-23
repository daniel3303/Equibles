using System.Text;
using Equibles.Core.AutoWiring;
using Equibles.Media.BusinessLogic;
using Equibles.Sec.BusinessLogic.Processing;
using Equibles.Sec.Data.Models;
using Equibles.Sec.Data.Models.Chunks;
using Equibles.Sec.Repositories;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Equibles.Sec.BusinessLogic.Search;

/// <summary>
/// Tells the funds of a filing apart in its passages. A fund family files one report for many funds and it is cut into
/// passages by size, so a passage does not say whose it is and can hold the end of one fund and the start of the next.
/// </summary>
[Service(ServiceLifetime.Scoped)]
public class FundPassages
{
    // Far more than the reports of one fund hold; a fund past it keeps the passages of its newest filings.
    private const int MaxOwnChunks = 2048;

    // Each text is one read of the content store, one after the other.
    private const int MaxDocumentTexts = 25;

    private readonly DocumentFundSectionRepository _sections;
    private readonly DocumentRepository _documents;
    private readonly IFileManager _fileManager;
    private readonly ILogger<FundPassages> _logger;

    public FundPassages(
        DocumentFundSectionRepository sections,
        DocumentRepository documents,
        IFileManager fileManager,
        ILogger<FundPassages> logger
    )
    {
        _sections = sections;
        _documents = documents;
        _fileManager = fileManager;
        _logger = logger;
    }

    /// <summary>The passages that hold a part of the fund, or null when none is known.</summary>
    public async Task<FundPassageScope> OwnScope(
        string seriesId,
        Guid? documentId,
        IReadOnlyCollection<DocumentType> documentTypes,
        DateOnly? startDate,
        DateOnly? endDate,
        CancellationToken cancellationToken
    )
    {
        var chunkIds = await _sections.GetChunkIds(
            seriesId,
            MaxOwnChunks,
            documentId,
            documentTypes,
            startDate,
            endDate,
            cancellationToken
        );
        return chunkIds.Count == 0 ? null : FundPassageScope.Own(seriesId, chunkIds);
    }

    /// <summary>
    /// The passages with only the fund's own part of each. One that matched in another fund's part alone is left out. So
    /// is one that needs its document's text to be cut when that was not read, and the answer says so.
    /// </summary>
    /// <param name="texts">
    /// The texts read so far for this search, by document; null for one that could not be read. Each call adds its own.
    /// </param>
    public async Task<FundCut> CutToFund(
        string seriesId,
        IReadOnlyList<Chunk> chunks,
        string query,
        SearchMatch match,
        Dictionary<Guid, string> texts,
        CancellationToken cancellationToken
    )
    {
        var documentIds = chunks.Select(chunk => chunk.DocumentId).Distinct().ToList();
        var sections = await _sections
            .GetByDocuments(documentIds)
            .Where(section => section.SeriesId == seriesId)
            .OrderBy(section => section.StartPosition)
            .ToListAsync(cancellationToken);
        var partsByDocument = sections
            .GroupBy(section => section.DocumentId)
            .ToDictionary(group => group.Key, group => Join(group));

        var kept = new List<Chunk>();
        var dropped = new List<Guid>();
        var unread = false;
        foreach (var chunk in chunks)
        {
            var parts = Within(partsByDocument.GetValueOrDefault(chunk.DocumentId) ?? [], chunk);
            if (parts is [var whole] && whole == (chunk.StartPosition, chunk.EndPosition))
            {
                kept.Add(chunk);
                continue;
            }
            if (parts.Count == 0)
            {
                dropped.Add(chunk.Id);
                continue;
            }
            if (
                !texts.TryGetValue(chunk.DocumentId, out var text)
                && texts.Count < MaxDocumentTexts
            )
                texts[chunk.DocumentId] = text = await ReadText(
                    chunk.DocumentId,
                    cancellationToken
                );
            // A text shorter than its parts is not the one they were found in.
            if (text == null || parts[^1].End > text.Length)
            {
                unread = true;
                dropped.Add(chunk.Id);
            }
            else if (BestPart(chunk, text, parts, query, match) is { } part)
                kept.Add(part);
            else
                dropped.Add(chunk.Id);
        }
        return new FundCut(kept, dropped, unread);
    }

    /// <summary>
    /// The funds of each passage by chunk id. A passage of a filing that declares no fund has no entry.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, PassageFunds>> NameFunds(
        IReadOnlyCollection<Chunk> chunks,
        CancellationToken cancellationToken = default
    )
    {
        var named = new Dictionary<Guid, PassageFunds>();
        var documentIds = chunks.Select(chunk => chunk.DocumentId).Distinct().ToList();
        if (documentIds.Count == 0)
            return named;
        var funds = await _sections
            .GetDeclaredFunds(documentIds)
            .Select(fund => new
            {
                fund.DocumentId,
                fund.SeriesId,
                fund.Name,
            })
            .ToListAsync(cancellationToken);
        if (funds.Count == 0)
            return named;
        var names = funds.ToDictionary(
            fund => (fund.DocumentId, fund.SeriesId),
            fund => string.IsNullOrWhiteSpace(fund.Name) ? fund.SeriesId : fund.Name
        );
        var declaring = funds.Select(fund => fund.DocumentId).ToHashSet();
        var sections = (
            await _sections
                .GetByDocuments(declaring)
                .OrderBy(section => section.StartPosition)
                .ToListAsync(cancellationToken)
        ).ToLookup(section => section.DocumentId);

        foreach (var chunk in chunks.Where(chunk => declaring.Contains(chunk.DocumentId)))
        {
            var held = sections[chunk.DocumentId]
                .Where(section =>
                    section.StartPosition < chunk.EndPosition
                    && section.EndPosition > chunk.StartPosition
                )
                .ToList();
            var covered = Within(Join(held), chunk).Sum(part => part.End - part.Start);
            named[chunk.Id] = new PassageFunds(
                held.Select(section => names[(section.DocumentId, section.SeriesId)])
                    .Distinct()
                    .ToList(),
                InPart: covered < chunk.EndPosition - chunk.StartPosition
            )
            {
                OtherParts = sections[chunk.DocumentId]
                    .Where(section => held.TrueForAll(own => own.SeriesId != section.SeriesId))
                    .Select(section => (section.StartPosition, section.EndPosition))
                    .ToList(),
            };
        }
        return named;
    }

    // Sections in order; two that touch are one part.
    private static List<(int Start, int End)> Join(IEnumerable<DocumentFundSection> sections)
    {
        var parts = new List<(int Start, int End)>();
        foreach (var section in sections)
        {
            if (parts.Count > 0 && parts[^1].End >= section.StartPosition)
                parts[^1] = (parts[^1].Start, Math.Max(parts[^1].End, section.EndPosition));
            else
                parts.Add((section.StartPosition, section.EndPosition));
        }
        return parts;
    }

    private static List<(int Start, int End)> Within(
        List<(int Start, int End)> parts,
        Chunk chunk
    ) =>
        parts
            .Select(part =>
                (
                    Start: Math.Max(part.Start, chunk.StartPosition),
                    End: Math.Min(part.End, chunk.EndPosition)
                )
            )
            .Where(part => part.Start < part.End)
            .ToList();

    // The part to show is the one that answers: most of the query's words, then the longest.
    private static Chunk BestPart(
        Chunk chunk,
        string text,
        List<(int Start, int End)> parts,
        string query,
        SearchMatch match
    )
    {
        var words = SearchWords.In(query);
        var telling = SearchWords.Telling(words);
        // A passage whose every match stands in the other fund's part does not answer for this one.
        var foundByWords = SearchWords.CountHeld(telling, chunk.Content) > 0;
        return parts
            .Select(part => PartOf(chunk, text, part))
            .Where(part => part.Content.Length > 0)
            .Where(part => match != SearchMatch.Phrase || HoldsPhrase(part.Content, words))
            .Select(part => (Part: part, Held: SearchWords.CountHeld(telling, part.Content)))
            .Where(part => part.Held > 0 || !foundByWords || HoldsForm(part.Part.Content, telling))
            .OrderByDescending(part => part.Held)
            .ThenByDescending(part => part.Part.Content.Length)
            .Select(part => part.Part)
            .FirstOrDefault();
    }

    // The full-text fallback finds "fee" for "fees", so the fund's part can answer with another form of the word.
    private static bool HoldsForm(string content, HashSet<string> words) =>
        SearchWords.In(content).Any(held => words.Any(word => IsForm(held.Text, word)));

    private static bool IsForm(string one, string other) =>
        Math.Min(one.Length, other.Length) >= 3
        && Math.Abs(one.Length - other.Length) <= 3
        && (
            one.StartsWith(other, StringComparison.Ordinal)
            || other.StartsWith(one, StringComparison.Ordinal)
        );

    private static bool HoldsPhrase(string content, List<SearchWord> phrase)
    {
        var held = SearchWords.In(content);
        return Enumerable
            .Range(0, Math.Max(0, held.Count - phrase.Count + 1))
            .Any(start =>
                phrase
                    .Select((word, index) => held[start + index].Text == word.Text)
                    .All(same => same)
            );
    }

    // A copy: the stored chunk is tracked, and its text must stay as it is.
    private static Chunk PartOf(Chunk chunk, string text, (int Start, int End) part) =>
        new()
        {
            Id = chunk.Id,
            Index = chunk.Index,
            StartPosition = part.Start,
            EndPosition = part.End,
            StartLineNumber = text.AsSpan(0, part.Start).Count('\n') + 1,
            Content = ChunkingStrategy.ReadPiece(text, part.Start, part.End),
            DocumentType = chunk.DocumentType,
            Ticker = chunk.Ticker,
            ReportingDate = chunk.ReportingDate,
            DocumentId = chunk.DocumentId,
            Document = chunk.Document,
            CreationTime = chunk.CreationTime,
        };

    private async Task<string> ReadText(Guid documentId, CancellationToken cancellationToken)
    {
        // The content store takes no token, so a search out of time stops before the next read.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var document = await _documents.GetWithContent(documentId, cancellationToken);
            var bytes =
                document?.Content == null ? null : await _fileManager.GetContent(document.Content);
            return bytes == null ? null : Encoding.UTF8.GetString(bytes);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogWarning(
                exception,
                "Reading the text of document {DocumentId} to tell its funds apart failed",
                documentId
            );
            return null;
        }
    }
}
