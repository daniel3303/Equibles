using System.Xml.Linq;
using Equibles.Integrations.Sec.Models;
using Equibles.Sec.Data.Models;
using Equibles.Sec.HostedService.Services;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// Reads the contract section of recorded Form NPORT-P reports. Each excerpt keeps the report's
/// header, its fund totals and the investment rows named in the test, unedited.
/// </summary>
public class NportDerivativeParserTests
{
    // ProShares UltraPro QQQ at 2026-08-31: ten swaps and a future, all named "N/A".
    private const string LeveragedFund = "nport-p-0002071691-26-025355-excerpt.txt";

    // Fidelity Macro Opportunities Fund's whole schedule at its last 2024 report.
    private const string MacroFund = "nport-p-0001752724-25-005690-excerpt.txt";

    [Fact]
    public void LeveragedFund_StatesEachContractsExposureBesideItsValue()
    {
        var filing = Parse(LeveragedFund);

        var contracts = Contracts(filing);
        contracts.Should().HaveCount(11);
        contracts
            .Should()
            .OnlyContain(c => c.NportHolding == null, "the parser leaves the inverse unset");
        filing
            .Holdings.Where(h => h.Derivatives.Count > 0)
            .Sum(h => h.ValueUsd)
            .Should()
            .BeApproximately(8_675_766_137.97m, 0.01m);
        contracts.Sum(c => c.NotionalAmount).Should().BeApproximately(94_525_517_362.96m, 0.01m);
        (contracts.Sum(c => c.NotionalAmount) / filing.NetAssets)
            .Should()
            .BeApproximately(2.617m, 0.001m);
        contracts
            .Select(c =>
                (
                    c.Category,
                    c.CounterpartyName,
                    c.ReferenceName,
                    c.ExpirationDate,
                    c.NotionalAmount
                )
            )
            .Should()
            .OnlyHaveUniqueItems("the page showed eleven identical N/A rows");

        var swap = contracts.Single(c => c.CounterpartyName == "Bank of America NA");
        swap.Category.Should().Be("SWP");
        swap.CounterpartyLei.Should().Be("B4TYDEB6GKMZO031MB27");
        swap.ReferenceName.Should().Be("NASDAQ-100 Index");
        swap.IndexIdentifier.Should().Be("NDX");
        swap.NotionalCurrency.Should().Be("USD");
        swap.ExpirationDate.Should().Be(new DateOnly(2027, 11, 4));
        swap.UnrealizedAppreciation.Should().Be(827542074.16000068m);
        swap.PayType.Should().Be("Floating");
        swap.PayFloatingIndex.Should().Be("FEDL01");
        swap.PayFloatingSpread.Should().Be(1.15m);
        swap.ReceiveFloatingIndex.Should().BeNull("the filer states N/A");
        swap.PayoffProfile.Should().BeNull("a swap states no direction");
    }

    [Fact]
    public void Contracts_KeepTheirPlaceInTheSchedule()
    {
        var filing = Parse(LeveragedFund);

        filing.Holdings[0].Derivatives.Should().BeEmpty("the first row is a share");
        Contracts(filing)
            .Select(c => c.SchedulePosition)
            .Should()
            .Equal(Enumerable.Range(2, 11), "the contracts follow the share, in filing order");
    }

    // The section names what the contract is written on. Stored as the holding's own identifier it
    // would count the fund among the owners of that stock.
    [Fact]
    public void WrittenOption_KeepsTheReferenceOutOfTheHoldingsIdentifiers()
    {
        var filing = Parse("nport-p-0000910472-26-017278-excerpt.txt");

        var holding = filing.Holdings.Single(h => h.Title == "NVDA 16OCT26 P196.50 FLEX");
        holding.Cusip.Should().BeNull();
        holding.Isin.Should().BeNull();
        var option = holding.Derivatives.Should().ContainSingle().Subject;
        option.Category.Should().Be("OPT");
        option.ReferenceCusip.Should().Be("67066G104");
        option.ReferenceName.Should().Be("NVIDIA CORP");
        option.ReferenceTitle.Should().Be("NVIDIA CORP COM");
        option.PutOrCall.Should().Be("Put");
        option.WrittenOrPurchased.Should().Be("Written");
        option.ShareCount.Should().Be(-60m);
        option.StrikePrice.Should().Be(196.50m);
        option.StrikeCurrency.Should().Be("USD");
        option.ExpirationDate.Should().Be(new DateOnly(2026, 10, 16));
        option.NotionalAmount.Should().BeNull("an option states shares, not a notional");
        option.UnrealizedAppreciation.Should().Be(45696m);
        holding.ValueUsd.Should().Be(-2267.03m, "an option's value is not its gain");
    }

    [Fact]
    public void MacroFund_ReadsEveryKindAndLeavesOtherHoldingsAlone()
    {
        var filing = Parse(MacroFund);

        filing.Holdings.Should().HaveCount(28);
        filing
            .Holdings.Should()
            .OnlyContain(h =>
                Math.Abs(h.ValueUsd / filing.NetAssets * 100 - h.PercentValue) < 0.0001m
            );
        Contracts(filing)
            .GroupBy(c => c.Category)
            .ToDictionary(g => g.Key, g => g.Count())
            .Should()
            .BeEquivalentTo(
                new Dictionary<string, int>
                {
                    ["OPT"] = 4,
                    ["SWP"] = 3,
                    ["FUT"] = 7,
                    ["FWD"] = 4,
                }
            );
        filing
            .Holdings.Where(h => h.Derivatives.Count == 0)
            .Should()
            .HaveCount(10)
            .And.OnlyContain(h => !h.AssetCategory.StartsWith('D') || h.AssetCategory == "DBT");
    }

    [Fact]
    public void ShortFuture_KeepsTheFiledSignAndDirection()
    {
        var future = Holding(MacroFund, "SP500 MIC EMIN FUTDEC24 HWAZ4").Derivatives.Single();

        future.PayoffProfile.Should().Be("Short");
        future.NotionalAmount.Should().Be(-341408.40m);
        future.UnrealizedAppreciation.Should().Be(-2901.60m);
        future.ExpirationDate.Should().Be(new DateOnly(2024, 12, 20));
        future.IndexIdentifier.Should().Be("783786106");
        future
            .ReferenceCusip.Should()
            .BeNull("an index identifier is text, whatever it looks like");
    }

    [Fact]
    public void ForeignBondFutures_KeepReferenceOtherIdentifierWithoutInferringCusip()
    {
        var german = Holding(MacroFund, "EURO-SCHATZ FUT DEC24 DUZ4").Derivatives.Single();
        german.Category.Should().Be("FUT");
        german.PayoffProfile.Should().Be("Long");
        german.ReferenceName.Should().Be("GERMANY FEDERAL REPUBLIC OF");
        german
            .ReferenceTitle.Should()
            .Be("EURO-SCHATZ FUT UNDERLYING GENERIC IV FOR FUTURES TRADING");
        german.ReferenceOtherIdentifier.Should().Be("093992HT5");
        german.ReferenceOtherDescription.Should().Be("Internal");
        german.ReferenceCusip.Should().BeNull();
        german.ReferenceIsin.Should().BeNull();
        german.ReferenceTicker.Should().BeNull();
        german.NotionalAmount.Should().Be(5143572.12m);
        german.NotionalCurrency.Should().Be("EUR");

        var japanese = Holding(MacroFund, "10YR MINI JGB FUT DEC24 BJZ4").Derivatives.Single();
        japanese.Category.Should().Be("FUT");
        japanese.PayoffProfile.Should().Be("Short");
        japanese.ReferenceName.Should().Be("JAPAN GOVERNMENT OF");
        japanese
            .ReferenceTitle.Should()
            .Be("JPN 10Y BOND FUT UNDERLYING GENERIC IV FOR FUTURES TRADING");
        japanese.ReferenceOtherIdentifier.Should().Be("473999MK3");
        japanese.ReferenceOtherDescription.Should().Be("Internal");
        japanese.ReferenceCusip.Should().BeNull();
        japanese.ReferenceIsin.Should().BeNull();
        japanese.ReferenceTicker.Should().BeNull();
        japanese.NotionalAmount.Should().Be(-2887547.76m);
        japanese.NotionalCurrency.Should().Be("JPY");
    }

    [Fact]
    public void FxForward_StatesTwoAmountsAndNoNotional()
    {
        var forward = Holding(MacroFund, "FX Forward: BRL/USD settle 2025-01-03")
            .Derivatives.Single();

        forward.Category.Should().Be("FWD");
        forward.PurchasedAmount.Should().Be(2198000m);
        forward.PurchasedCurrency.Should().Be("BRL");
        forward.SoldAmount.Should().Be(387695.35m);
        forward.SoldCurrency.Should().Be("USD");
        forward.ExpirationDate.Should().Be(new DateOnly(2025, 1, 3));
        forward.NotionalAmount.Should().BeNull();
        forward.NotionalCurrency.Should().BeNull();
        forward.UnrealizedAppreciation.Should().Be(-10122.94m);
    }

    // T. Rowe Price Multi-Sector Income ETF: the swap under a swaption is a contract of its own,
    // whose notional the filer leaves "N/A".
    [Fact]
    public void Swaption_KeepsTheSwapItIsWrittenOn()
    {
        var filing = Parse("nport-p-0001099263-26-011047-excerpt.txt");

        var rows = filing.Holdings.Single(h => h.AssetCategory == "DIR" && Kind(h) == "SWO");
        rows.Derivatives.Select(r => (r.Ordinal, r.Part))
            .Should()
            .Equal((0, NportDerivativePart.Contract), (1, NportDerivativePart.Underlying));
        var swaption = rows.Derivatives[0];
        swaption.PrincipalAmount.Should().Be(2353000m);
        swaption.PrincipalCurrency.Should().Be("USD");
        swaption.NotionalAmount.Should().BeNull();
        swaption.ShareCount.Should().BeNull();
        swaption.StrikePrice.Should().Be(4.16m);
        swaption.ExpirationDate.Should().Be(new DateOnly(2028, 6, 30));
        var underlying = rows.Derivatives[1];
        underlying.Category.Should().Be("SWP");
        underlying.Title.Should().Be("USD SOFR IRS 7/5/2058 REC FIXED");
        underlying.ReceiveType.Should().Be("Fixed");
        underlying.ReceiveFixedRate.Should().Be(4.16m);
        underlying.PayFloatingIndex.Should().Be("USD-SOFR-COMPOUND");
        underlying.ExpirationDate.Should().Be(new DateOnly(2058, 7, 5));
        underlying.NotionalAmount.Should().BeNull();
        underlying.NotionalCurrency.Should().BeNull("a currency without its amount says nothing");
    }

    // FS Multi-Strategy Alternatives Fund: swaps on a filer's own basket list what is in it.
    [Fact]
    public void BasketSwap_ListsItsComponentsInFilingOrder()
    {
        var filing = Parse("nport-p-0002048251-26-010439-excerpt.txt");

        var basket = filing.Holdings.Single(h => h.Cusip == "TFXMRGU03").Derivatives;
        basket.Select(r => r.Ordinal).Should().Equal(Enumerable.Range(0, 7));
        basket[0].Part.Should().Be(NportDerivativePart.Contract);
        basket[0].NotionalAmount.Should().Be(-39232401.33m);
        basket[0].PayFixedRate.Should().Be(0.1m);
        basket[0].ReceiveType.Should().Be("Other");
        basket[0].ReceiveDescription.Should().Be("equity-performance leg");
        basket.Skip(1).Should().OnlyContain(r => r.Part == NportDerivativePart.Component);
        basket[2].ReferenceName.Should().Be("US Dollar Spot");
        basket[2].ReferenceTicker.Should().Be("USD Currency");
        basket[2].ComponentValue.Should().Be(36332110.12832223m);
        basket[2].ComponentCurrency.Should().Be("USD");

        var bond = filing.Holdings.Single(h => h.Cusip == "TRS620625").Derivatives;
        bond.Should().HaveCount(2);
        bond[0].IndexIdentifier.Should().Be("BBG01VRM4FM0");
        bond[0].ReferenceIsin.Should().BeNull();
        bond[1].ReferenceIsin.Should().Be("US505742AS58");
    }

    // Ellington Credit Company: a swap that states every identifier of its reference, a warrant
    // worth its filed zero gain, and a credit default swap that names no reference at all.
    [Fact]
    public void EveryFiledIdentifierAndAnAbsentReferenceAreKeptAsStated()
    {
        const string file = "nport-p-0000894189-26-032012-excerpt.txt";

        var swap = Holding(file, "BKLN.BCI-LDN.Swap").Derivatives.Single();
        swap.ReferenceCusip.Should().Be("46138G508");
        swap.ReferenceIsin.Should().Be("US46138G5080");
        swap.ReferenceTicker.Should().Be("BKLN");
        swap.NotionalAmount.Should().Be(-20474000m);
        swap.ReceiveType.Should().Be("Floating");
        swap.ReceiveFloatingIndex.Should().Be("OBFR01");
        swap.ReceiveFloatingSpread.Should().Be(37.5m);
        swap.ReceiveAmount.Should().Be(2206.64m);
        swap.ReceiveCurrency.Should().Be("USD");
        swap.PayType.Should().Be("Other");
        swap.PayDescription.Should().Be("UNREALIZED GAIN/LOSS AND INCOME/EXPENSE FROM UNDERLYING");
        swap.PayAmount.Should().BeNull();
        swap.PayCurrency.Should().BeNull();
        swap.UpfrontPaymentAmount.Should().Be(0m);
        swap.UpfrontPaymentCurrency.Should().Be("USD");
        swap.UpfrontReceiptAmount.Should().Be(0m);
        swap.UpfrontReceiptCurrency.Should().Be("USD");

        var warrant = Holding(file, "Careismatic Brands Warrants").Derivatives.Single();
        warrant.Category.Should().Be("WAR");
        warrant.CounterpartyLei.Should().BeNull();
        warrant.ReferenceCusip.Should().BeNull("the filer states N/A");
        warrant.ReferenceOtherIdentifier.Should().Be("Careismatic");
        warrant.ReferenceOtherDescription.Should().Be("User Defined");
        warrant.StrikePrice.Should().Be(0m);
        warrant.UnrealizedAppreciation.Should().Be(0m, "a filed zero is not an absent amount");

        var credit = Holding(file, "ITRX.EUR.XOVR.38.10-20").Derivatives.Single();
        credit.ReferenceName.Should().BeNull();
        credit.NotionalAmount.Should().Be(10000000m);
        credit.NotionalCurrency.Should().Be("EUR");
        credit.ReceiveType.Should().Be("Fixed");
        credit.ReceiveFixedRate.Should().Be(0m);
        credit.ReceiveAmount.Should().Be(0m);
        credit.ReceiveCurrency.Should().Be("EUR");
        credit.PayType.Should().Be("Fixed");
        credit.PayFixedRate.Should().Be(5m);
        credit.PayAmount.Should().Be(-13888.89m);
        credit.PayCurrency.Should().Be("EUR");
        credit.UpfrontPaymentAmount.Should().Be(0m);
        credit.UpfrontPaymentCurrency.Should().Be("EUR");
        credit.UpfrontReceiptAmount.Should().Be(932800m);
        credit.UpfrontReceiptCurrency.Should().Be("EUR");
    }

    // No recording has an "OTH" contract with a list of notionals or two counterparties, so this
    // follows the form's schema.
    [Fact]
    public void ContractWithSeveralCounterpartiesAndNotionals_KeepsThemAll()
    {
        var filing = Parse(
            XElement.Parse(
                """
                <edgarSubmission><formData><genInfo/><invstOrSecs>
                  <invstOrSec><name>N/A</name><valUSD>5</valUSD><derivativeInfo>
                    <othDeriv derivCat="OTH" othDesc="Variance swap">
                      <counterparties><counterpartyName>First Bank</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                      <counterparties><counterpartyName>Second Bank</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                      <descRefInstrmnt>
                        <otherRefInst>
                          <issuerName>Foreign Issuer</issuerName>
                          <issueTitle>Series A</issueTitle>
                          <identifiers>
                            <other otherDesc="SEDOL" value="B1YW440"/>
                            <other otherDesc="FIGI" value="BBG000C6K6G9"/>
                          </identifiers>
                        </otherRefInst>
                      </descRefInstrmnt>
                      <terminationDt>N/A</terminationDt>
                      <notionalAmts><notionalAmt amt="10.5" curCd="USD"/><notionalAmt amt="7" curCd="EUR"/></notionalAmts>
                      <delta>XXXX</delta><unrealizedAppr>N/A</unrealizedAppr>
                    </othDeriv>
                  </derivativeInfo></invstOrSec>
                </invstOrSecs></formData></edgarSubmission>
                """
            )
        );

        var rows = filing.Holdings.Single().Derivatives;
        rows.Select(r =>
                (
                    r.Part,
                    r.CounterpartyName,
                    r.NotionalAmount,
                    r.NotionalCurrency,
                    r.ReferenceOtherIdentifier,
                    r.ReferenceOtherDescription
                )
            )
            .Should()
            .Equal(
                (NportDerivativePart.Contract, "First Bank", 10.5m, "USD", "B1YW440", "SEDOL"),
                (NportDerivativePart.Counterparty, "Second Bank", null, null, null, null),
                (NportDerivativePart.Notional, null, 7m, "EUR", null, null),
                (NportDerivativePart.Identifier, null, null, null, "BBG000C6K6G9", "FIGI")
            );
        rows[0].Description.Should().Be("Variance swap");
        rows[0].ExpirationDate.Should().BeNull();
        rows[0].UnrealizedAppreciation.Should().BeNull();
        var contract = NportContract.Read(rows);
        contract
            .Name.Should()
            .Be(
                "Variance swap on Foreign Issuer (Series A), First Bank, Second Bank, notionals USD 10.5 and EUR 7"
            );
        contract.Notional.Should().BeNull();
    }

    // The page showed these eleven rows alike; their names and notionals now tell them apart.
    [Fact]
    public void LeveragedFund_NamesEachContractFromItsFiledTerms()
    {
        var contracts = Parse(LeveragedFund)
            .Holdings.Select(h => (Holding: h, Contract: NportContract.Read(h.Derivatives)))
            .Where(pair => pair.Contract != null)
            .ToList();

        var names = contracts
            .Select(pair => NportContract.DisplayName(pair.Holding, pair.Contract))
            .ToList();
        names.Should().HaveCount(11).And.OnlyHaveUniqueItems();
        names
            .Should()
            .Contain("Swap on NASDAQ-100 Index, Bank of America NA, ends 2027-11-04")
            .And.OnlyContain(name => !name.Contains("N/A"));
        contracts
            .Sum(pair => pair.Contract.Notional)
            .Should()
            .BeApproximately(94_525_517_362.96m, 0.01m);
    }

    [Theory]
    [InlineData(
        "nport-p-0000910472-26-017278-excerpt.txt",
        "NVDA 16OCT26 P196.50 FLEX",
        "Written put option on NVIDIA CORP COM, strike USD 196.5"
    )]
    [InlineData(
        MacroFund,
        "FX Forward: BRL/USD settle 2025-01-03",
        "Forward, buys BRL 2,198,000, sells USD 387,695.35"
    )]
    public void Contract_IsNamedByWhatItsKindStates(string file, string title, string start)
    {
        var contract = NportContract.Read(Holding(file, title).Derivatives);

        contract.Name.Should().StartWith(start);
        contract.Notional.Should().BeNull("the report states none, and none is computed");
    }

    [Fact]
    public void SwaptionName_StatesTheSwapUnderIt()
    {
        var swaption = Parse("nport-p-0001099263-26-011047-excerpt.txt")
            .Holdings.Single(h => Kind(h) == "SWO");

        NportContract
            .Read(swaption.Derivatives)
            .Name.Should()
            .Contain("swaption on swap on USD SOFR IRS 7/5/2058 REC FIXED")
            .And.EndWith("expires 2028-06-30");
    }

    [Fact]
    public void ContractWithSeveralNotionals_ListsThemInsteadOfPickingOne()
    {
        var contract = NportContract.Read([
            new NportDerivative
            {
                Category = "OTH",
                Description = "Variance swap",
                NotionalAmount = 10.5m,
                NotionalCurrency = "USD",
            },
            new NportDerivative
            {
                Ordinal = 1,
                Part = NportDerivativePart.Notional,
                NotionalAmount = 7m,
                NotionalCurrency = "EUR",
            },
        ]);

        contract.Name.Should().Be("Variance swap, notionals USD 10.5 and EUR 7");
        contract.Notional.Should().BeNull();
    }

    [Fact]
    public void ContractWithExtraReferenceIdentifiers_IgnoresOverflowRowsAndFallsBackToPrimaryIdentifier()
    {
        var filing = Parse(
            XElement.Parse(
                """
                <edgarSubmission><formData><genInfo/><invstOrSecs>
                  <invstOrSec><name>N/A</name><valUSD>5</valUSD><derivativeInfo>
                    <swapDeriv derivCat="SWP">
                      <descRefInstrmnt>
                        <otherRefInst>
                          <issuerName>N/A</issuerName>
                          <issueTitle>N/A</issueTitle>
                          <identifiers>
                            <cusip value="000000000"/>
                            <other otherDesc="SEDOL" value="B1YW440"/>
                            <other otherDesc="FIGI" value="BBG000C6K6G9"/>
                          </identifiers>
                        </otherRefInst>
                      </descRefInstrmnt>
                      <notionalAmt>2500</notionalAmt><curCd>EUR</curCd>
                    </swapDeriv>
                  </derivativeInfo></invstOrSec>
                  <invstOrSec><name>N/A</name><valUSD>10</valUSD><derivativeInfo>
                    <swapDeriv derivCat="SWP">
                      <descRefInstrmnt>
                        <indexBasketInfo>
                          <indexName>Custom Basket</indexName>
                          <components>
                            <component>
                              <othIndName>Foreign Line</othIndName>
                              <identifiers>
                                <other otherDesc="SEDOL" value="B1YW440"/>
                                <other otherDesc="FIGI" value="BBG000C6K6G9"/>
                              </identifiers>
                            </component>
                          </components>
                        </indexBasketInfo>
                      </descRefInstrmnt>
                      <notionalAmt>5000</notionalAmt><curCd>USD</curCd>
                    </swapDeriv>
                  </derivativeInfo></invstOrSec>
                </invstOrSecs></formData></edgarSubmission>
                """
            )
        );

        var unlabelled = filing.Holdings[0].Derivatives;
        unlabelled
            .Select(r => r.Part)
            .Should()
            .Equal(NportDerivativePart.Contract, NportDerivativePart.Identifier);
        var first = NportContract.Read(unlabelled);
        first.Name.Should().Be("Swap on B1YW440");
        first.Notional.Should().Be(2500m);
        first.NotionalCurrency.Should().Be("EUR");

        var basket = filing.Holdings[1].Derivatives;
        basket
            .Select(r => r.Part)
            .Should()
            .Equal(
                NportDerivativePart.Contract,
                NportDerivativePart.Component,
                NportDerivativePart.Identifier
            );
        var second = NportContract.Read(basket);
        second.Name.Should().Be("Swap on Custom Basket");
        second.Notional.Should().Be(5000m);
        second.NotionalCurrency.Should().Be("USD");
    }

    // An index swap files its return leg as "Floating" with no index, or as "Other": neither is a
    // rate, so the legs are named only where the report identifies both.
    [Theory]
    [InlineData("Fixed", null, "Floating", "USD-SOFR", "Swap, receives fixed, pays USD-SOFR")]
    [InlineData("Floating", "USD-SOFR", "Fixed", null, "Swap, receives USD-SOFR, pays fixed")]
    [InlineData("Floating", null, "Floating", "FEDL01", "Swap")]
    [InlineData("Floating", "OBFR01", "Other", null, "Swap")]
    [InlineData("Fixed", null, "Fixed", null, "Swap")]
    [InlineData(null, null, null, null, "Swap")]
    public void SwapName_StatesItsLegsOnlyWhereTheReportIdentifiesBoth(
        string receives,
        string receivesIndex,
        string pays,
        string paysIndex,
        string name
    ) =>
        NportContract
            .Read([
                new NportDerivative
                {
                    Category = "SWP",
                    ReceiveType = receives,
                    ReceiveFloatingIndex = receivesIndex,
                    PayType = pays,
                    PayFloatingIndex = paysIndex,
                },
            ])
            .Name.Should()
            .Be(name);

    [Fact]
    public void DisplayName_KeepsAFiledNameAndSaysWhenTermsAreNotStored()
    {
        var swap = NportContract.Read([
            new NportDerivative { Category = "SWP", ReferenceName = "S&P 500" },
        ]);

        NportContract
            .DisplayName("Example Bank", "DE", swap)
            .Should()
            .Be("Example Bank: Swap on S&P 500");
        NportContract.DisplayName("N/A", "DE", swap).Should().Be("Swap on S&P 500");
        NportContract.DisplayName(null, "DE", null).Should().Be(NportContract.UnreadName);
        NportContract.DisplayName("Apple Inc", "EC", null).Should().Be("Apple Inc");
        NportContract.DisplayName(null, "DBT", null).Should().BeNull();
    }

    [Fact]
    public void NestedDerivative_KeepsCounterpartiesAndNotionalsOffTheParentOption()
    {
        var filing = Parse(
            XElement.Parse(
                """
                <edgarSubmission><formData><genInfo/><invstOrSecs>
                  <invstOrSec><name>N/A</name><valUSD>12</valUSD><derivativeInfo>
                    <optionSwaptionWarrantDeriv derivCat="OPT">
                      <counterparties><counterpartyName>Parent Bank</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                      <putOrCall>Call</putOrCall>
                      <writtenOrPur>Purchased</writtenOrPur>
                      <descRefInstrmnt>
                        <nestedDerivInfo>
                          <othDeriv derivCat="OTH" othDesc="Variance swap">
                            <counterparties><counterpartyName>Nested Bank One</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                            <counterparties><counterpartyName>Nested Bank Two</counterpartyName><counterpartyLei>N/A</counterpartyLei></counterparties>
                            <descRefInstrmnt>
                              <otherRefInst>
                                <issuerName>Foreign Issuer</issuerName>
                                <issueTitle>Series A</issueTitle>
                              </otherRefInst>
                            </descRefInstrmnt>
                            <notionalAmts><notionalAmt amt="10.5" curCd="USD"/><notionalAmt amt="7" curCd="EUR"/></notionalAmts>
                          </othDeriv>
                        </nestedDerivInfo>
                      </descRefInstrmnt>
                      <shareNo>100</shareNo>
                      <exercisePrice>5</exercisePrice>
                      <exercisePriceCurCd>USD</exercisePriceCurCd>
                      <expDt>2027-06-30</expDt>
                    </optionSwaptionWarrantDeriv>
                  </derivativeInfo></invstOrSec>
                </invstOrSecs></formData></edgarSubmission>
                """
            )
        );

        var rows = filing.Holdings.Single().Derivatives;
        rows.Select(r => r.Part)
            .Should()
            .Equal(
                NportDerivativePart.Contract,
                NportDerivativePart.Underlying,
                NportDerivativePart.Counterparty,
                NportDerivativePart.Notional
            );

        var option = NportContract.Read(rows);
        option
            .Name.Should()
            .Be(
                "Purchased call option on variance swap on Foreign Issuer (Series A), strike USD 5, Parent Bank, expires 2027-06-30"
            );
        option.Notional.Should().BeNull();
        option.NotionalCurrency.Should().BeNull();

        var withTopLevel = NportContract.Read([
            new NportDerivative
            {
                Ordinal = 0,
                Part = NportDerivativePart.Contract,
                Category = "OTH",
                Description = "Collar",
                CounterpartyName = "First Bank",
                NotionalAmount = 100m,
                NotionalCurrency = "USD",
            },
            new NportDerivative
            {
                Ordinal = 1,
                Part = NportDerivativePart.Counterparty,
                CounterpartyName = "Second Bank",
            },
            new NportDerivative
            {
                Ordinal = 2,
                Part = NportDerivativePart.Counterparty,
                CounterpartyName = "first bank",
            },
            new NportDerivative
            {
                Ordinal = 3,
                Part = NportDerivativePart.Underlying,
                Category = "OTH",
                Description = "Variance swap",
                CounterpartyName = "Nested Bank",
                NotionalAmount = 10.5m,
                NotionalCurrency = "USD",
            },
            new NportDerivative
            {
                Ordinal = 4,
                Part = NportDerivativePart.Counterparty,
                CounterpartyName = "Second Nested Bank",
            },
            new NportDerivative
            {
                Ordinal = 5,
                Part = NportDerivativePart.Notional,
                NotionalAmount = 7m,
                NotionalCurrency = "EUR",
            },
        ]);
        withTopLevel.Name.Should().Be("Collar on variance swap, First Bank, Second Bank");
        withTopLevel.Notional.Should().Be(100m);
        withTopLevel.NotionalCurrency.Should().Be("USD");
    }

    [Fact]
    public void MacroFund_DistinguishesFuturesByFiledTitleAndStatesDirection()
    {
        var filing = Parse(MacroFund);

        var fiveYear = filing.Holdings.Single(h => h.Title == "US 5YR NOTE (CBT) FUT DEC24 FVZ4");
        var twoYear = filing.Holdings.Single(h => h.Title == "US 2YR NOTE (CBT) FUT DEC24 TUZ4");
        var shortEmini = filing.Holdings.Single(h => h.Title == "SP500 MIC EMIN FUTDEC24 HWAZ4");

        NportContract
            .DisplayName(fiveYear, NportContract.Read(fiveYear.Derivatives))
            .Should()
            .Be(
                "US 5YR NOTE (CBT) FUT DEC24 FVZ4: Long future on UST NOTES 0% 06/30/2040, CHICAGO BOARD OF TRADE, expires 2024-12-31"
            );
        NportContract
            .DisplayName(twoYear, NportContract.Read(twoYear.Derivatives))
            .Should()
            .Be(
                "US 2YR NOTE (CBT) FUT DEC24 TUZ4: Long future on UST NOTES 0% 06/30/2040, CHICAGO BOARD OF TRADE, expires 2024-12-31"
            );
        NportContract
            .DisplayName(shortEmini, NportContract.Read(shortEmini.Derivatives))
            .Should()
            .Be(
                "SP500 MIC EMIN FUTDEC24 HWAZ4: Short future on S and P 500 INDX, CHICAGO MERCANTILE EXCH INC, expires 2024-12-20"
            );

        filing
            .Holdings.Where(h => h.Derivatives.Count > 0)
            .Select(h => NportContract.DisplayName(h, NportContract.Read(h.Derivatives)))
            .Should()
            .HaveCount(18)
            .And.OnlyHaveUniqueItems();

        var future = NportContract.Read([
            new NportDerivative
            {
                Category = "FUT",
                PayoffProfile = "Long",
                ReferenceName = "S&P 500",
                CounterpartyName = "CME",
            },
        ]);
        NportContract
            .DisplayName("CME", "DE", future, "N/A")
            .Should()
            .Be("Long future on S&P 500, CME");
        NportContract
            .DisplayName("CME", "DE", future, "Futures Contract")
            .Should()
            .Be("Long future on S&P 500, CME");
        NportContract
            .DisplayName("CME", "DE", future, "S&P 500")
            .Should()
            .Be("Long future on S&P 500, CME");

        var forward = NportContract.Read([
            new NportDerivative
            {
                Category = "FWD",
                PurchasedAmount = 100m,
                PurchasedCurrency = "EUR",
                SoldAmount = 110m,
                SoldCurrency = "USD",
            },
        ]);
        NportContract
            .DisplayName(null, "DFE", forward, "FX Forward")
            .Should()
            .Be("Forward, buys EUR 100, sells USD 110");
        NportContract
            .DisplayName(null, "DFE", forward, "EUR/USD 3M Forward")
            .Should()
            .Be("EUR/USD 3M Forward: Forward, buys EUR 100, sells USD 110");
    }

    private static List<NportDerivative> Contracts(NportFiling filing) =>
        filing
            .Holdings.SelectMany(h => h.Derivatives)
            .Where(row => row.Part == NportDerivativePart.Contract)
            .ToList();

    private static string Kind(NportHolding holding) =>
        holding.Derivatives.FirstOrDefault()?.Category;

    private static NportHolding Holding(string file, string title) =>
        Parse(file).Holdings.Single(h => h.Title == title);

    private static NportFiling Parse(string file) => Parse(XDocument.Parse(Read(file)).Root);

    private static NportFiling Parse(XElement root) =>
        NportFilingProcessor.ParseEntity(
            root,
            companyId: null,
            new FilingData { AccessionNumber = "0000000000-26-000001", Form = "NPORT-P" }
        );

    private static string Read(string file) =>
        File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "TestAssets", "Sec", "Nport", file)
        );
}
