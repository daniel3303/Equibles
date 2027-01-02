using Equibles.Data;
using Equibles.Sec.Data.Models;
using Equibles.TestSupport;
using Xunit;

namespace Equibles.IntegrationTests.Helpers;

// Historical bridge contracts run on the last schema that contained those bridges.
// Normal runtime tests use ParadeDbFixture and the fully retired production schema.
public sealed class HistoricalEquityDbFixture : ParadeDbFixture
{
    protected override string MigrationTarget =>
        "20260913025100_PreserveHoldingObservationIdentity";
    protected override bool IncludeLegacyMappings => true;
    protected override IModuleConfiguration HistoricalMappings => new ConsolidatedFactMappings();

    // Consolidated reads filter on fact source and statement ownership. Only this fixture
    // adds both to the historical schema, so it needs a distinct cached model.
    private sealed class ConsolidatedFactMappings : HistoricalSchemaTestMappings
    {
        internal ConsolidatedFactMappings() { }

        protected override bool HasFinancialFactSource => true;
        protected override bool HasReportedStatementOwnership => true;
    }

    // Added by 20261029100726_AddCashDividendPriceAdjustmentUnservedTime (the reconcile selection
    // filters on it), by RecordSupersededDividendExDate, AddCashDividendKinds, AddCashDividendInKind, AddCashDividendConversion
    // and AddCashDividendRefusal (current
    // dividend inserts write them), by AddGovernmentContractCountry (every contract insert writes it) and by
    // AddEquityListingWasReferenceListed (the issuer merge carries the mark over in SQL), as do
    // AddFiscalYearLabelOffset and AddFiscalYearNamingSource (it carries the naming over); AddEquityIssuerSuccession's table
    // is read by the fails-to-deliver CUSIP seeder and every CUSIP write; MarkRepeatedInsiderReports' column is written by
    // every insider trade insert; AddCrowdfundingOfferingsAndMarketWideFormD's FormDFiling columns are written by every
    // Form D insert; AddEquityIssuerPreviousPresentation's column is read by every US ticker lookup;
    // AddInsiderTradingPlans' and AddDocumentChunkReplay's Document columns are written by every document insert;
    // AddDocumentStatedPeriod's column is read back by every document insert and update;
    // AddReportedStatementKindVersion's columns are written by every statement insert;
    // AddFilingRegistrantRole's column is read with every issuer.
    // Current XBRL cover extraction records the document that proved a title and checks SecArchiveDocument for copies.
    // Every 13F import records its filings in Form13FSubmission (AddForm13FSubmission).
    // Every SEC cover extraction stores its evidence and the dimension sets it names (AddIssuerCoverEvidence).
    // The FTD sweep reads and writes its claim dates and span table on the same historical schema.
    protected override string PostMigrationSql =>
        "ALTER TABLE \"CashDividend\" ADD COLUMN \"PriceAdjustmentUnservedTime\" timestamp with time zone NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"SupersededPriceExDate\" date NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"Kinds\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ReturnOfCapitalPerShare\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConvertedFromCurrency\" character varying(3) NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConvertedFromAmountPerShare\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConversionRate\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"ConversionRateDate\" date NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"SecondSourceAmountPerShare\" numeric NULL;"
        + "ALTER TABLE \"CashDividend\" ADD COLUMN \"InKindPerShare\" numeric NULL;"
        + "ALTER TABLE \"GovernmentContract\" ADD COLUMN \"CountryCode\" character varying(2) NOT NULL DEFAULT 'US';"
        + "ALTER TABLE \"EquityListing\" ADD COLUMN \"WasReferenceListed\" boolean NOT NULL DEFAULT false;"
        + "ALTER TABLE \"EquityIssuer\" ADD COLUMN \"FiscalYearLabelOffset\" integer NULL;"
        + "ALTER TABLE \"EquityIssuer\" ADD COLUMN \"FiscalYearLabelOffsetSource\" integer NULL;"
        + "ALTER TABLE \"EquityIssuer\" ADD COLUMN \"FilingFiscalYearLabelOffset\" integer NULL;"
        + "ALTER TABLE \"EquityIssuer\" ADD COLUMN \"FilingMajorityFiscalYearLabelOffset\" integer NULL;"
        + "CREATE TABLE \"EquityIssuerSuccession\" (\"Id\" uuid PRIMARY KEY, \"EquityIssuerId\" uuid NOT NULL REFERENCES \"EquityIssuer\" (\"Id\"), "
        + "\"PredecessorCik\" character varying(10) NOT NULL, \"SuccessorCik\" character varying(10) NOT NULL, "
        + "\"Ticker\" character varying(32) NOT NULL, \"HandoverOn\" date NOT NULL, \"ReleasedCusip\" character varying(9) NULL, "
        + "\"ReleasedIsin\" character varying(12) NULL, \"CreationTime\" timestamp with time zone NOT NULL);"
        + "ALTER TABLE \"InsiderTransaction\" ADD COLUMN \"RepeatOfAccessionNumber\" character varying(32) NULL;"
        + "ALTER TABLE \"FormDFiling\" ADD COLUMN \"FileNumber\" character varying(32) NULL;"
        + "ALTER TABLE \"FormDFiling\" ADD COLUMN \"FilerCik\" character varying(16) NULL;"
        + "ALTER TABLE \"FormDFiling\" ADD COLUMN \"IsLatestNotice\" boolean NOT NULL DEFAULT true;"
        + "ALTER TABLE \"EquityIssuerPresentation\" ADD COLUMN \"PreviousEquityListingId\" uuid NULL;"
        + "ALTER TABLE \"EquityListingCusipEvidence\" ADD COLUMN \"FirstSettledOn\" date NULL;"
        + "ALTER TABLE \"EquityListingCusipEvidence\" ADD COLUMN \"LastSettledOn\" date NULL;"
        + "CREATE TABLE \"FailToDeliverCusipSpan\" (\"Cusip\" character varying(9) NOT NULL, "
        + "\"Symbol\" character varying(32) NOT NULL, \"FirstSettledOn\" date NOT NULL, \"LastSettledOn\" date NOT NULL, "
        + "PRIMARY KEY (\"Cusip\", \"Symbol\"));"
        + "ALTER TABLE \"IssuerSecurityRegistration\" ADD COLUMN \"FullTitleDocumentId\" uuid NULL;"
        + "ALTER TABLE \"IssuerSecurityRegistration\" ADD COLUMN \"FullTitleXbrlContentId\" uuid NULL;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"TradingPlansAttempts\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"TradingPlansVersion\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"XbrlFactsAttemptVersion\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"ChunkerVersion\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"ChunkReplayFailedAt\" timestamp with time zone NULL;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"ChunkReplayAwaitingEmbeddingAt\" timestamp with time zone NULL;"
        + "ALTER TABLE \"Document\" ADD COLUMN \"StatedReportingForDate\" date "
        + $"GENERATED ALWAYS AS ({Document.StatedPeriodSql}) VIRTUAL;"
        + "ALTER TABLE \"EquityIssuer\" ADD COLUMN \"FilesAsCoRegistrant\" boolean NULL;"
        + "ALTER TABLE \"FinancialFact\" ADD COLUMN \"Decimals\" integer NULL;"
        + "ALTER TABLE \"FinancialFact\" ADD COLUMN \"Source\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"ReportedFinancialStatement\" ADD COLUMN \"KindVersion\" integer NOT NULL DEFAULT 0;"
        + "ALTER TABLE \"ReportedFinancialStatement\" ADD COLUMN \"IsLimitedScope\" boolean NOT NULL DEFAULT false;"
        + "ALTER TABLE \"ReportedFinancialStatement\" ADD COLUMN \"TitleKind\" integer NULL;"
        + """
            ALTER TABLE "Document" ADD COLUMN "ReportedStatementsOwnershipKey" character varying(320) NULL;
            ALTER TABLE "ReportedFinancialStatement" ADD COLUMN "OwnershipKey" character varying(320) NULL;
            CREATE TABLE "IssuerCoverStatement" (
                "Id" uuid PRIMARY KEY,
                "EquityIssuerId" uuid NOT NULL REFERENCES "EquityIssuer" ("Id"),
                "DocumentId" uuid UNIQUE NOT NULL REFERENCES "Document" ("Id") ON DELETE CASCADE,
                "AccessionNumber" character varying(32) NOT NULL,
                "Form" text NOT NULL,
                "FiledDate" date NOT NULL,
                "FileNumber" character varying(32) NULL,
                "IsShellCompany" boolean NULL,
                "RegistrantRole" integer NOT NULL DEFAULT 0,
                "RegistrantMember" character varying(256) NULL
            );
            CREATE TABLE "SecSubmissionParty" (
                "Id" uuid PRIMARY KEY,
                "AccessionNumber" character varying(20) NOT NULL,
                "Role" character varying(32) NOT NULL,
                "Cik" character varying(10) NOT NULL,
                "BlockOrdinal" integer NOT NULL,
                "ConformedName" character varying(256) NULL,
                "FileNumber" character varying(32) NULL,
                "FilingDate" date NOT NULL,
                "Form" character varying(32) NOT NULL,
                "HeaderSource" character varying(256) NOT NULL,
                "EvidenceDigest" character varying(64) NOT NULL,
                UNIQUE ("AccessionNumber", "Role", "Cik", "BlockOrdinal")
            );
            CREATE TABLE "SecArchiveDocument" (
                "DocumentId" uuid PRIMARY KEY REFERENCES "Document" ("Id") ON DELETE CASCADE,
                "AccessionNumber" character varying(20) UNIQUE NOT NULL,
                "FilerCik" character varying(10) NOT NULL,
                "Form" character varying(32) NOT NULL,
                "FilingDate" date NOT NULL,
                "SentAt" timestamp with time zone NULL
            );
            CREATE TABLE "Form13FSubmission" (
                "Id" uuid NOT NULL CONSTRAINT "PK_Form13FSubmission" PRIMARY KEY,
                "AccessionNumber" character varying(32) NOT NULL,
                "FilerCik" character varying(16) NOT NULL,
                "ReportDate" date NOT NULL,
                "FilingDate" date NOT NULL,
                "IsAmendment" boolean NOT NULL,
                "AmendmentType" integer NULL,
                "DataSetFileName" character varying(128) NULL
            );
            CREATE UNIQUE INDEX "IX_Form13FSubmission_AccessionNumber" ON "Form13FSubmission" ("AccessionNumber");
            CREATE INDEX "IX_Form13FSubmission_DataSetFileName" ON "Form13FSubmission" ("DataSetFileName");
            CREATE INDEX "IX_Form13FSubmission_FilerCik_ReportDate" ON "Form13FSubmission" ("FilerCik", "ReportDate");
            CREATE TABLE "FinancialDimensionSet" (
                "Key" character varying(64) PRIMARY KEY,
                "CreationTime" timestamp with time zone NOT NULL
            );
            CREATE TABLE "FinancialDimensionSetMember" (
                "DimensionSetKey" character varying(64) NOT NULL REFERENCES "FinancialDimensionSet" ("Key") ON DELETE CASCADE,
                "Axis" character varying(256) NOT NULL,
                "Member" character varying(256) NOT NULL,
                PRIMARY KEY ("DimensionSetKey", "Axis", "Member")
            );
            CREATE TABLE "IssuerCoverEvidence" (
                "Id" uuid PRIMARY KEY,
                "EquityIssuerId" uuid NOT NULL REFERENCES "EquityIssuer" ("Id"),
                "DocumentId" uuid UNIQUE NOT NULL REFERENCES "Document" ("Id") ON DELETE CASCADE,
                "XbrlContentId" uuid NOT NULL REFERENCES "File" ("Id") ON DELETE CASCADE,
                "AccessionNumber" character varying(32) NOT NULL,
                "Form" text NOT NULL,
                "FiledDate" date NOT NULL,
                "ReaderVersion" integer NOT NULL,
                "Attempts" integer NOT NULL,
                "AttemptVersion" integer NOT NULL,
                "AttemptedAt" timestamp with time zone NULL
            );
            CREATE TABLE "IssuerCoverRegistration" (
                "Id" uuid PRIMARY KEY,
                "IssuerCoverEvidenceId" uuid NOT NULL REFERENCES "IssuerCoverEvidence" ("Id") ON DELETE CASCADE,
                "RowNumber" integer NOT NULL,
                "ContextId" character varying(512) NULL,
                "PeriodStart" date NULL,
                "PeriodEnd" date NULL,
                "DimensionsKey" character varying(64) NULL,
                "ClassEvidence" integer NOT NULL,
                "ClassAxis" character varying(256) NULL,
                "ClassMember" character varying(256) NULL,
                "RegistrantEvidence" integer NOT NULL,
                "RegistrantCik" character varying(16) NULL,
                "FilerCik" character varying(16) NULL,
                "LegalEntityMember" character varying(256) NULL,
                "Conflicts" integer NOT NULL,
                "Title" character varying(500) NOT NULL,
                "TradingSymbol" character varying(32) NULL,
                "FiledTradingSymbol" character varying(100) NULL,
                "ExchangeName" character varying(100) NULL
            );
            CREATE TABLE "IssuerCoverShareCount" (
                "Id" uuid PRIMARY KEY,
                "IssuerCoverEvidenceId" uuid NOT NULL REFERENCES "IssuerCoverEvidence" ("Id") ON DELETE CASCADE,
                "RowNumber" integer NOT NULL,
                "ContextId" character varying(512) NULL,
                "PeriodStart" date NULL,
                "PeriodEnd" date NULL,
                "DimensionsKey" character varying(64) NULL,
                "ClassEvidence" integer NOT NULL,
                "ClassAxis" character varying(256) NULL,
                "ClassMember" character varying(256) NULL,
                "RegistrantEvidence" integer NOT NULL,
                "RegistrantCik" character varying(16) NULL,
                "FilerCik" character varying(16) NULL,
                "LegalEntityMember" character varying(256) NULL,
                "Conflicts" integer NOT NULL,
                "Value" numeric NULL,
                "Unit" character varying(32) NULL,
                "Decimals" integer NULL,
                "AsOfDate" date NULL
            );
            """;
}

[CollectionDefinition(Name)]
public sealed class HistoricalEquityDbCollection : ICollectionFixture<HistoricalEquityDbFixture>
{
    public const string Name = "Historical equity migrations";
}
