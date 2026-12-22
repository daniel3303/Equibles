using System.Data;
using System.Text.Json;
using Equibles.CommonStocks.Repositories;
using Equibles.Integrations.NasdaqNordic.Notices;
using Microsoft.EntityFrameworkCore;

namespace Equibles.EquityMarkets.HostedService.Services.NordicNotices;

// The exchange's notices as source evidence, one record per feed item and one per page, both keyed by the notice's
// address. An item is kept before its page is read, so a page that fails is still owed once the feed has moved on.
public class NordicNoticeArchive(IServiceScopeFactory scopeFactory)
{
    public const string ItemSource = "nasdaq-nordic-notice-items";
    public const string PageSource = "nasdaq-nordic-notice-pages";

    public async Task StoreItems(
        IReadOnlyCollection<NasdaqNordicNoticeItem> items,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        var keys = items.Select(item => item.Address.ToString()).ToList();
        var stored = await evidence
            .GetAll()
            .Where(record => record.Source == ItemSource && keys.Contains(record.SourceRecordKey))
            .Select(record => record.SourceRecordKey)
            .ToListAsync(cancellationToken);
        var fresh = items
            .Where(item => !stored.Contains(item.Address.ToString()))
            .DistinctBy(item => item.Address)
            .ToList();
        if (fresh.Count == 0)
            return;
        await using var transaction = await evidence.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        foreach (var item in fresh)
        {
            await evidence.Append(
                ItemSource,
                item.Address.ToString(),
                JsonSerializer.Serialize(
                    new
                    {
                        item.Title,
                        item.Market,
                        item.Publisher,
                        item.Category,
                        item.PublishedAt,
                    }
                ),
                cancellationToken
            );
        }
        await transaction.CommitAsync(cancellationToken);
    }

    // Notices the feeds named whose page is not stored, oldest first.
    public async Task<List<NasdaqNordicNoticeAddress>> GetUnread(
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var records = scope
            .ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>()
            .GetAll();
        var keys = await records
            .Where(item =>
                item.Source == ItemSource
                && !records.Any(page =>
                    page.Source == PageSource && page.SourceRecordKey == item.SourceRecordKey
                )
            )
            .GroupBy(item => item.SourceRecordKey)
            .OrderBy(item => item.Min(record => record.CapturedAt))
            .Select(item => item.Key)
            .ToListAsync(cancellationToken);
        return keys.Select(NasdaqNordicNoticeAddress.TryParse)
            .Where(address => address != null)
            .ToList();
    }

    public async Task<bool> HasPage(
        NasdaqNordicNoticeAddress address,
        CancellationToken cancellationToken
    )
    {
        var key = address.ToString();
        await using var scope = scopeFactory.CreateAsyncScope();
        return await scope
            .ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>()
            .GetAll()
            .AnyAsync(
                record => record.Source == PageSource && record.SourceRecordKey == key,
                cancellationToken
            );
    }

    public async Task StorePage(
        NasdaqNordicNoticeAddress address,
        NasdaqNordicNoticePage page,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var evidence =
            scope.ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>();
        await using var transaction = await evidence.CreateTransaction(
            IsolationLevel.ReadCommitted,
            cancellationToken
        );
        await evidence.Append(
            PageSource,
            address.ToString(),
            JsonSerializer.Serialize(
                new { Page = page, Facts = Facts(NasdaqNordicNoticeReader.Read(page)) }
            ),
            cancellationToken
        );
        await transaction.CommitAsync(cancellationToken);
    }

    // The notices stored since a day, each read again from its text: the stored facts record what was understood then,
    // and a later release that recognises one more statement applies to the notices already here.
    public async Task<List<NordicStoredNotice>> Read(
        DateTime storedSince,
        CancellationToken cancellationToken
    )
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var records = await scope
            .ServiceProvider.GetRequiredService<EquityDirectorySourceRecordRepository>()
            .GetAll()
            .Where(record => record.Source == PageSource && record.CapturedAt >= storedSince)
            .Select(record => new
            {
                record.SourceRecordKey,
                record.CapturedAt,
                record.PayloadJson,
            })
            .ToListAsync(cancellationToken);
        return records
            .Select(record =>
            {
                var page = JsonSerializer.Deserialize<StoredPage>(record.PayloadJson).Page;
                return new NordicStoredNotice(
                    NasdaqNordicNoticeAddress.TryParse(record.SourceRecordKey),
                    page.PublishedAt ?? record.CapturedAt,
                    NasdaqNordicNoticeReader.Read(page)
                );
            })
            .ToList();
    }

    internal static object Facts(NasdaqNordicNoticeEvent stated) =>
        new
        {
            Kind = stated.Kind.ToString(),
            stated.Reason,
            stated.StatedIsins,
            Market = stated.Market?.Slug,
            stated.Isin,
            stated.Symbol,
            stated.OrderBookId,
            stated.MarketIdentifierCode,
            stated.TradingCurrency,
            FromBoard = stated.FromBoard?.ToString(),
            stated.LastTradingDay,
            ToBoard = stated.ToBoard?.ToString(),
            stated.FirstTradingDay,
            stated.Conditional,
        };

    private sealed class StoredPage
    {
        public NasdaqNordicNoticePage Page { get; set; }
    }
}
