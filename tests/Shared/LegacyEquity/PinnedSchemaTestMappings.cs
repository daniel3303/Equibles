using Equibles.CommonStocks.Data.Models;
using Equibles.Congress.Data.Models;
using Equibles.CorporateActions.Data.Models;
using Equibles.Data;
using Equibles.Holdings.Data.Models;
using Equibles.InsiderTrading.Data.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Models;
using Microsoft.EntityFrameworkCore;

namespace Equibles.TestSupport;

// A context that runs the current model on a schema pinned before a later migration must not map the
// columns that migration adds, or every write to the table fails on the pinned database.
internal class PinnedSchemaTestMappings : IModuleConfiguration
{
    internal PinnedSchemaTestMappings() { }

    protected virtual bool HasPreviousPresentation => false;
    protected virtual bool HasFinancialFactSource => false;
    protected virtual bool HasReportedStatementOwnership => false;

    public void ConfigureEntities(ModelBuilder builder)
    {
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.NameAliases);

        // Added by AddFilingRegistrantRole.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FilesAsCoRegistrant);

        // Added by 20261022224629_AddIssuerSecRegistrantProfile.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.StateOfIncorporation);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.BusinessStateOrCountry);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.PeriodicReportFileNumber);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.BdcElectionFiledOn);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.BdcWithdrawalFiledOn);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.BdcHistoryReadOn);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.SecRegistrantProfileReadOn);

        // Added by 20261027130419_AddEquityIssuerWebsiteRecheck.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.WebsiteDiscoveryVersion);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.WebsiteRecheckProbeFailedAt);

        // Added by 20261105144620_AddEquityIssuerWebsiteLivenessCheck.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.WebsiteLivenessCheckedAt);

        // Added by 20261106020552_AddCashDividendRecordAndPaymentDates.
        builder.Entity<CashDividend>().Ignore(dividend => dividend.RecordDate);
        builder.Entity<CashDividend>().Ignore(dividend => dividend.PaymentDate);

        // Added by 20261114233511_AddFiscalYearEndMonthChange.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FiscalYearEndMonthBeforeChange);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FiscalYearEndMonthChangedAt);

        // Added by 20261115205700_AddFiscalYearLabelOffset.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FiscalYearLabelOffset);

        // Added by 20261229022414_AddFiscalYearNamingSource.
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FiscalYearLabelOffsetSource);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FilingFiscalYearLabelOffset);
        builder.Entity<EquityIssuer>().Ignore(issuer => issuer.FilingMajorityFiscalYearLabelOffset);

        // Added by 20261115031017_NportHoldingLendingCashCollateral.
        builder.Entity<NportHolding>().Ignore(holding => holding.LendingCashCollateralValue);

        // Added by 20261229165411_AddNportHoldingDebtTerms.
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtSectionStated);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtMaturityDate);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtCouponKind);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtAnnualizedRate);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtInDefault);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtInterestInArrears);
        builder.Entity<NportHolding>().Ignore(holding => holding.DebtInterestPaidInKind);

        // Added by 20261115153855_AddEquityListingWasReferenceListed.
        builder.Entity<EquityListing>().Ignore(listing => listing.WasReferenceListed);

        // Added by 20261223071530_AddSecondLineMarker.
        builder.Entity<EquityListing>().Ignore(listing => listing.IsSecondLine);
        builder.Entity<EquityListing>().Ignore(listing => listing.SecondLineIsin);

        // Added by 20260928022742_AddDurableImportRecovery.
        builder.Entity<FinancialFactsSyncStatus>().Ignore(status => status.ImportAttemptId);
        builder.Entity<FinancialFactsSyncStatus>().Ignore(status => status.ImportAttempts);
        builder.Entity<FinancialFactsSyncStatus>().Ignore(status => status.NextAttemptAt);

        // Added by 20261007201000_AddInsiderTransactionOwnerRelationship.
        builder.Entity<InsiderTransaction>().Ignore(transaction => transaction.OwnerRelationship);

        // Added by 20261020060313_AddInsiderOwnershipVehicle.
        builder.Entity<InsiderTransaction>().Ignore(transaction => transaction.NatureOfOwnership);
        builder
            .Entity<InsiderTransaction>()
            .Ignore(transaction => transaction.OwnershipNatureFootnoteIds);

        // Added by 20261020075430_AddInsiderBalanceFootnotes.
        builder.Entity<InsiderTransaction>().Ignore(transaction => transaction.BalanceFootnoteIds);

        // Added by 20261014150246_SplitShareCountEvidence.
        builder.Entity<StockSplit>().Ignore(split => split.ShareCountEvidence);
        builder.Entity<StockSplit>().Ignore(split => split.ShareCountEvidenceAsOf);
        builder.Entity<StockSplit>().Ignore(split => split.ShareCountEvidenceTime);

        // Added by 20261222232335_SplitPerShareEvidence.
        builder.Entity<StockSplit>().Ignore(split => split.PerShareEvidence);
        builder.Entity<StockSplit>().Ignore(split => split.PerShareEvidenceAsOf);
        builder.Entity<StockSplit>().Ignore(split => split.PerShareEvidenceTime);

        // Added by StockSplitDepositaryRatioOnly.
        builder.Entity<StockSplit>().Ignore(split => split.DepositaryRatioOnly);

        // Added by 20261223171937_StockSplitPriceHistoryEvidence.
        builder.Entity<StockSplit>().Ignore(split => split.PriceHistoryEvidence);
        builder.Entity<StockSplit>().Ignore(split => split.PriceHistoryEvidenceFrom);
        builder.Entity<StockSplit>().Ignore(split => split.PriceHistoryEvidenceTo);
        builder.Entity<StockSplit>().Ignore(split => split.PriceHistoryEvidenceTime);

        // Added by 20261014214216_DocumentAcceptedAt.
        builder.Entity<Document>().Ignore(document => document.AcceptedAt);

        // Added by AddReportedStatementOwnership.
        if (!HasReportedStatementOwnership)
        {
            builder.Entity<Document>().Ignore(document => document.ReportedStatementsOwnershipKey);
            builder
                .Entity<ReportedFinancialStatement>()
                .Ignore(statement => statement.OwnershipKey);
        }

        // Added by 20261010015440_AddListingActivityConcentrationColumns.
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.CurrentValue);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.CurrentFilerCount);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.HolderValueSquaredSum);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.TopOneValue);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.TopFiveValue);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.TopTenValue);

        // Added by 20261020085548_SeparateUnmatchedStockActivity.
        builder.Entity<StockQuarterlyActivity>().Ignore(row => row.UnmatchedCurrentShares);
        builder.Entity<StockQuarterlyActivity>().Ignore(row => row.UnmatchedPreviousShares);
        builder.Entity<StockQuarterlyActivity>().Ignore(row => row.UnmatchedCurrentValue);
        builder.Entity<StockQuarterlyActivity>().Ignore(row => row.UnmatchedPreviousValue);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.UnmatchedCurrentShares);
        builder.Entity<StockQuarterlyListingActivity>().Ignore(row => row.UnmatchedPreviousShares);
        builder.Entity<StockQuarterlyActivityCombined>().Ignore(row => row.UnmatchedCurrentShares);
        builder.Entity<StockQuarterlyActivityCombined>().Ignore(row => row.UnmatchedPreviousShares);
        builder.Entity<StockQuarterlyActivityCombined>().Ignore(row => row.UnmatchedCurrentValue);
        builder.Entity<StockQuarterlyActivityCombined>().Ignore(row => row.UnmatchedPreviousValue);

        // Added by 20261015133022_DocumentAsFiledPdf.
        builder.Entity<Document>().Ignore(document => document.AsFiledPdfContent);
        builder.Entity<Document>().Ignore(document => document.AsFiledPdfContentId);

        // Added by 20261017121009_AddHolderIdentityNumbers.
        builder.Entity<InstitutionalHolder>().Ignore(holder => holder.SecFileNumber);
        builder.Entity<InstitutionalHolder>().Ignore(holder => holder.IdentityAccession);

        // Added by 20261017145057_AddNCenFilingParserVersion.
        builder.Entity<NCenFiling>().Ignore(filing => filing.ParserVersion);
        builder.Entity<NCenFiling>().Ignore(filing => filing.ReprocessAttempts);

        // Added by 20261017205920_AddFinancialFactSource.
        if (!HasFinancialFactSource)
            builder.Entity<FinancialFact>().Ignore(fact => fact.Source);

        // Added by 20261018160523_AddCongressLegislatorTerms.
        builder.Ignore<CongressMemberTerm>();
        builder.Ignore<CongressLegislator>();
        builder.Entity<CongressMember>().Ignore(member => member.BioguideIdSource);

        // Added by 20261223030000_AddSilentUsMovedOn.
        builder
            .Entity<EquityIssuerPresentation>()
            .Ignore(presentation => presentation.SilentUsMovedOn);

        // Added by 20261209220213_AddEquityIssuerPreviousPresentation.
        if (!HasPreviousPresentation)
        {
            builder
                .Entity<EquityIssuerPresentation>()
                .Ignore(presentation => presentation.PreviousListing);
            builder
                .Entity<EquityIssuerPresentation>()
                .Ignore(presentation => presentation.PreviousEquityListingId);
        }

        // Added by 20261222235339_AddCusipHandoverVerdict.
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.Security);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.EquitySecurityId);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.FirstSettledOn);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.LastSettledOn);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.ProofKind);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.ProofSource);
        builder.Entity<EquityIssuerCusipAlias>().Ignore(alias => alias.RuleVersion);
    }
}

// The historical fixtures add the previous-presentation column after their migrations, because every US ticker lookup
// reads it. A type of its own, since the model cache tells configurations apart by their types.
internal class HistoricalSchemaTestMappings : PinnedSchemaTestMappings
{
    // Not public, so the module scan leaves it out of every other test's model.
    internal HistoricalSchemaTestMappings() { }

    protected override bool HasPreviousPresentation => true;
}
