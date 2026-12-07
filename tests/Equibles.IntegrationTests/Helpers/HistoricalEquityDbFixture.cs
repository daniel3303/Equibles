using Xunit;

namespace Equibles.IntegrationTests.Helpers;

// Historical bridge contracts run on the last schema that contained those bridges.
// Normal runtime tests use ParadeDbFixture and the fully retired production schema.
public sealed class HistoricalEquityDbFixture : ParadeDbFixture
{
    protected override string MigrationTarget =>
        "20260913025100_PreserveHoldingObservationIdentity";
    protected override bool IncludeLegacyMappings => true;

    // Added by 20261029100726_AddCashDividendPriceAdjustmentUnservedTime (the reconcile selection
    // filters on it), by RecordSupersededDividendExDate, AddCashDividendKinds and AddCashDividendConversion (current
    // dividend inserts write them), by AddGovernmentContractCountry (every contract insert writes it) and by
    // AddEquityListingWasReferenceListed (the issuer merge carries the mark over in SQL) and by
    // MarkRepeatedInsiderReports (every insider trade insert writes it).
    protected override string PostMigrationSql =>
        "ALTER TABLE \"CashDividend\" ADD COLUMN \"PriceAdjustmentUnservedTime\" timestamp with time zone NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"SupersededPriceExDate\" date NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"Kinds\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ReturnOfCapitalPerShare\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConvertedFromCurrency\" character varying(3) NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConvertedFromAmountPerShare\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConversionRate\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConversionRateDate\" date NULL;"
        + "ALTER TABLE \"GovernmentContract\" ADD COLUMN \"CountryCode\" character varying(2) NOT NULL DEFAULT 'US';"
        + "ALTER TABLE \"EquityListing\" ADD COLUMN \"WasReferenceListed\" boolean NOT NULL DEFAULT false;"
        + "ALTER TABLE \"InsiderTransaction\" ADD COLUMN \"RepeatOfAccessionNumber\" character varying(32) NULL";
}

[CollectionDefinition(Name)]
public sealed class HistoricalEquityDbCollection : ICollectionFixture<HistoricalEquityDbFixture>
{
    public const string Name = "Historical equity migrations";
}
