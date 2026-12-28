using System.Globalization;
using Equibles.Sec.Data.Models;
using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.TestSupport;

/// <summary>
/// Quarterly reports of a bank that prints "Total non-interest income" and tags it <c>OperatingIncomeLoss</c>: Banner's
/// 10-Qs from March 2020 to September 2022, each with the facts it tags and its consolidated statement of operations from
/// net interest income to income before tax, the cost lines above their total left out.
/// </summary>
public static class RecordedBankStatements
{
    /// <summary>One filing's statement as SEC renders it.</summary>
    public sealed record Statement(
        string Accession,
        DocumentType Form,
        DateOnly Filed,
        DateOnly PeriodEnd,
        ReportedStatementPayload Payload
    )
    {
        public const string Title = "CONSOLIDATED STATEMENTS OF OPERATIONS";
        public const string Currency = "USD";
        public const long Scale = 1000;
    }

    /// <summary>Rows <see cref="RecordedBankQuarters.Read"/> takes.</summary>
    public const string Facts = """
        0000946673-20-000007 10-Q 2020-05-07 2019-01-01 2019-03-31 2019 Q1 NII=116104 OPINC=18125 AFTER=114104 COST=90014 PROV=2000 PROV2=2000 DOMESTIC=42215 IE=13892
        0000946673-20-000007 10-Q 2020-05-07 2020-01-01 2020-03-31 2020 Q1 NII=119258 OPINC=19165 AFTER=97510 COST=95185 PROV=21713 PROV2=21748 DOMESTIC=21490 IE=12407
        0000946673-21-000010 10-Q 2021-05-05 2020-01-01 2020-03-31 2020 Q1 NII=119258 OPINC=19165 AFTER=95788 COST=93463 PROV=21713 PROV3=23470 DOMESTIC=21490 IE=12407
        0000946673-21-000010 10-Q 2021-05-05 2021-01-01 2021-03-31 2021 Q1 NII=117661 OPINC=24272 AFTER=126912 COST=93527 PROV=-8035 PROV3=-9251 DOMESTIC=57657 IE=6860
        0000946673-21-000013 10-Q 2021-08-05 2020-01-01 2020-06-30 2020 Q2 NII=238838 OPINC=46885 AFTER=186745 COST=184005 PROV=51237 PROV3=52093 DOMESTIC=49625 IE=21574
        0000946673-21-000013 10-Q 2021-08-05 2020-04-01 2020-06-30 2020 Q2 NII=119580 OPINC=27720 AFTER=90957 COST=90542 PROV=29524 PROV3=28623 DOMESTIC=28135 IE=9167
        0000946673-21-000013 10-Q 2021-08-05 2021-01-01 2021-06-30 2021 Q2 NII=245215 OPINC=46608 AFTER=264722 COST=186151 PROV=-16135 PROV3=-19507 DOMESTIC=125179 IE=12871
        0000946673-21-000013 10-Q 2021-08-05 2021-04-01 2021-06-30 2021 Q2 NII=127554 OPINC=22336 AFTER=137810 COST=92624 PROV=-8100 PROV3=-10256 DOMESTIC=67522 IE=6011
        0000946673-21-000016 10-Q 2021-11-04 2020-01-01 2020-09-30 2020 Q3 NII=359864 OPINC=75107 AFTER=292591 COST=274033 PROV=64878 PROV3=67273 DOMESTIC=93665 IE=30129
        0000946673-21-000016 10-Q 2021-11-04 2020-07-01 2020-09-30 2020 Q3 NII=121026 OPINC=28222 AFTER=105846 COST=90028 PROV=13641 PROV3=15180 DOMESTIC=44040 IE=8555
        0000946673-21-000016 10-Q 2021-11-04 2021-01-01 2021-09-30 2021 Q3 NII=375361 OPINC=71942 AFTER=403506 COST=288296 PROV=-24985 PROV3=-28145 DOMESTIC=187152 IE=18593
        0000946673-21-000016 10-Q 2021-11-04 2021-07-01 2021-09-30 2021 Q3 NII=130146 OPINC=25334 AFTER=138784 COST=102145 PROV=-8850 PROV3=-8638 DOMESTIC=61973 IE=5722
        0000946673-22-000012 10-Q 2022-08-04 2021-01-01 2021-06-30 2021 Q2 NII=245215 OPINC=46608 AFTER=264722 COST=186151 PROV=-16135 PROV3=-19507 DOMESTIC=125179 FEE2=18697 IE=12871
        0000946673-22-000012 10-Q 2022-08-04 2021-04-01 2021-06-30 2021 Q2 NII=127554 OPINC=22336 AFTER=137810 COST=92624 PROV=-8100 PROV3=-10256 DOMESTIC=67522 FEE2=9758 IE=6011
        0000946673-22-000012 10-Q 2022-08-04 2022-01-01 2022-06-30 2022 Q2 NII=247665 OPINC=46600 AFTER=250092 COST=183248 PROV=-4232 PROV3=-2427 DOMESTIC=113444 FEE2=22189 IE=8227
        0000946673-22-000012 10-Q 2022-08-04 2022-04-01 2022-06-30 2022 Q2 NII=129011 OPINC=27173 AFTER=124477 COST=92053 PROV=3144 PROV3=4534 DOMESTIC=59597 FEE2=11000 IE=3990
        0000946673-22-000016 10-Q 2022-11-03 2021-01-01 2021-09-30 2021 Q3 NII=375361 OPINC=71942 AFTER=403506 COST=288296 PROV2=-28145 PROV3=-24985 DOMESTIC=187152 FEE2=29154 IE=18593
        0000946673-22-000016 10-Q 2022-11-03 2021-07-01 2021-09-30 2021 Q3 NII=130146 OPINC=25334 AFTER=138784 COST=102145 PROV2=-8638 PROV3=-8850 DOMESTIC=61973 FEE2=10457 IE=5722
        0000946673-22-000016 10-Q 2022-11-03 2022-01-01 2022-09-30 2022 Q3 NII=394108 OPINC=62185 AFTER=390448 COST=278282 PROV2=3660 PROV3=2115 DOMESTIC=174351 FEE2=33638 IE=12903
        0000946673-22-000016 10-Q 2022-11-03 2022-07-01 2022-09-30 2022 Q3 NII=146443 OPINC=15585 AFTER=140356 COST=95034 PROV2=6087 PROV3=6347 DOMESTIC=60907 FEE2=11449 IE=4676
        """;

    /// <summary>
    /// A filing's first line is its accession, form, filing date and period end, then each column's last day and
    /// months. A row is its depth and kind (a heading, a total or a line), its tag, its label and its thousands.
    /// </summary>
    private const string Statements = """
        0000946673-20-000007 10-Q 2020-05-07 2020-03-31 : 2020-03-31/3 2019-03-31/3
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 119258 116104
        0- us-gaap:ProvisionForLoanLeaseAndOtherLosses | Provision for losses on real estate held for sale | 21748 2000
        0- us-gaap:ProvisionForLoanAndLeaseLosses | PROVISION FOR CREDIT LOSSES | 21713 2000
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision for credit losses | 97510 114104
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 9803 12618
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Fees and Commissions, Mortgage Banking and Servicing | 10191 3415
        1- us-gaap:BankOwnedLifeInsuranceIncome | Bank-owned life insurance (BOLI) | 1050 1276
        1- us-gaap:OtherIncome | Miscellaneous | 2639 804
        0T us-gaap:OtherOperatingIncome | Other operating income | 23683 18113
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 78 1
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | -4596 11
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 19165 18125
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 95185 90014
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 21490 42215

        0000946673-21-000010 10-Q 2021-05-05 2021-03-31 : 2021-03-31/3 2020-03-31/3
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 117661 119258
        0- us-gaap:ProvisionForLoanLossesExpensed | (RECAPTURE)/PROVISION FOR CREDIT LOSSES | -9251 23470
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after (recapture)/provision for credit losses | 126912 95788
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 8939 9803
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Mortgage banking operations | 11440 10191
        1- us-gaap:BankOwnedLifeInsuranceIncome | Bank-owned life insurance (BOLI) | 1307 1050
        1- us-gaap:OtherIncome | Miscellaneous | 2042 2639
        0T us-gaap:OtherOperatingIncome | Other operating income | 23728 23683
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 485 78
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | 59 -4596
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 24272 19165
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 93527 93463
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 57657 21490

        0000946673-21-000013 10-Q 2021-08-05 2021-06-30 : 2021-06-30/3 2020-06-30/3 2021-06-30/6 2020-06-30/6
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 127554 119580 245215 238838
        0- us-gaap:ProvisionForLoanLossesExpensed | (RECAPTURE)/PROVISION FOR CREDIT LOSSES | -10256 28623 -19507 52093
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after (recapture)/provision for credit losses | 137810 90957 264722 186745
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 9758 7546 18697 17349
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Mortgage banking operations | 7478 14138 18918 24329
        1- us-gaap:BankOwnedLifeInsuranceIncome | Bank-owned life insurance (BOLI) | 1245 2317 2552 3367
        1- us-gaap:OtherIncome | Miscellaneous | 3720 1427 5762 4066
        0T us-gaap:OtherOperatingIncome | Other operating income | 22201 25428 45929 49111
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 77 93 562 171
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | 58 2199 117 -2397
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 22336 27720 46608 46885
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 92624 90542 186151 184005
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 67522 28135 125179 49625

        0000946673-21-000016 10-Q 2021-11-04 2021-09-30 : 2021-09-30/3 2020-09-30/3 2021-09-30/9 2020-09-30/9
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 130146 121026 375361 359864
        0- us-gaap:ProvisionForLoanLossesExpensed | (RECAPTURE)/PROVISION FOR CREDIT LOSSES | -8638 15180 -28145 67273
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after (recapture)/provision for credit losses | 138784 105846 403506 292591
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 10457 8742 29154 26091
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Mortgage banking operations | 9752 16562 28670 40891
        1- us-gaap:BankOwnedLifeInsuranceIncome | Bank-owned life insurance (BOLI) | 1245 1286 3797 4653
        1- us-gaap:OtherIncome | Miscellaneous | 2046 951 7808 5017
        0T us-gaap:OtherOperatingIncome | Other operating income | 23500 27541 69429 76652
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 56 644 618 815
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | 1778 37 1895 -2360
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 25334 28222 71942 75107
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 102145 90028 288296 274033
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 61973 44040 187152 93665

        0000946673-22-000012 10-Q 2022-08-04 2022-06-30 : 2022-06-30/3 2021-06-30/3 2022-06-30/6 2021-06-30/6
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 129011 127554 247665 245215
        0- us-gaap:ProvisionForLoanLossesExpensed | PROVISION (RECAPTURE) FOR CREDIT LOSSES | 4534 -10256 -2427 -19507
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision (recapture) for credit losses | 124477 137810 250092 264722
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 11000 9758 22189 18697
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Mortgage banking operations | 3978 7345 8418 18692
        1- us-gaap:BankOwnedLifeInsuranceIncome | BOLI | 2239 1245 3870 2552
        1- us-gaap:OtherIncome | Miscellaneous | 2051 3853 3734 5988
        0T us-gaap:OtherOperatingIncome | Other operating income | 19268 22201 38211 45929
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 32 77 467 562
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | 69 58 118 117
        0- banr:GainOnSaleOfBranchesIncludingRelatedDeposits | Gain on sale of branches, including related deposits | 7804 0 7804 0
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 27173 22336 46600 46608
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 92053 92624 183248 186151
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 59597 67522 113444 125179

        0000946673-22-000016 10-Q 2022-11-03 2022-09-30 : 2022-09-30/3 2021-09-30/3 2022-09-30/9 2021-09-30/9
        0T us-gaap:InterestIncomeExpenseNet | Net interest income | 146443 130146 394108 375361
        0- us-gaap:ProvisionForLoanLeaseAndOtherLosses | Provision for Loan, Lease, and Other Losses | 6087 -8638 3660 -28145
        0T us-gaap:InterestIncomeExpenseAfterProvisionForLoanLoss | Net interest income after provision (recapture) for credit losses | 140356 138784 390448 403506
        0A us-gaap:OtherIncomeAbstract | NON-INTEREST INCOME: |
        1- banr:TotalDepositFeesandOtherServiceCharges | Deposit fees and other service charges | 11449 10457 33638 29154
        1- us-gaap:FeesAndCommissionsMortgageBankingAndServicing | Mortgage banking operations | 105 9613 8523 28305
        1- us-gaap:BankOwnedLifeInsuranceIncome | BOLI | 1804 1245 5674 3797
        1- us-gaap:OtherIncome | Miscellaneous | 1689 2185 5423 8173
        0T us-gaap:OtherOperatingIncome | Other operating income | 15047 23500 53258 69429
        0- us-gaap:DebtAndEquitySecuritiesGainLoss | Net gain on sale of securities | 6 56 473 618
        0- us-gaap:IncreaseDecreaseInFinancialInstrumentsUsedInOperatingActivities | Net change in valuation of financial instruments carried at fair value | 532 1778 650 1895
        0- banr:GainOnSaleOfBranchesIncludingRelatedDeposits | Gain on sale of branches, including related deposits | 0 0 7804 0
        0T us-gaap:OperatingIncomeLoss | Total non-interest income | 15585 25334 62185 71942
        0A us-gaap:OtherExpensesAbstract | NON-INTEREST EXPENSE: |
        0T us-gaap:NoninterestExpense | Total non-interest expense | 95034 102145 278282 288296
        0T us-gaap:IncomeLossFromContinuingOperationsBeforeIncomeTaxesDomestic | Income before provision for income taxes | 60907 61973 174351 187152
        """;

    /// <summary>The statements, built anew on each call so that a test can change one.</summary>
    public static List<Statement> Read() => [.. Statements.Split("\n\n").Select(Read)];

    /// <summary>
    /// The facts of <see cref="Year"/>, which no filing holds: the nine months of September 2022's report as if they
    /// were its years, so that 2021 is its first three quarters exactly.
    /// </summary>
    public const string YearFacts = """
        0000000001-23-000001 10-K 2023-02-21 2022-01-01 2022-12-31 2022 FY NII=394108 OPINC=62185 AFTER=390448 COST=278282 PROV2=3660 DOMESTIC=174351
        0000000001-23-000001 10-K 2023-02-21 2021-01-01 2021-12-31 2021 FY NII=375361 OPINC=71942 AFTER=403506 COST=288296 PROV2=-28145 DOMESTIC=187152
        """;

    /// <summary>An annual report made of the same statement's two cumulative columns.</summary>
    public static Statement Year()
    {
        var payload = Read()[^1].Payload;
        payload.Columns.RemoveRange(0, 2);
        payload.Columns[0].PeriodEnd = new(2022, 12, 31);
        payload.Columns[1].PeriodEnd = new(2021, 12, 31);
        payload.Columns.ForEach(column => column.Duration = "12 Months Ended");
        payload.Rows.ForEach(row => row.Values.RemoveRange(0, 2));
        return new(
            "0000000001-23-000001",
            DocumentType.TenK,
            new(2023, 2, 21),
            new(2022, 12, 31),
            payload
        );
    }

    private static Statement Read(string filing)
    {
        var lines = filing.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var header = lines[0].Split(' ');
        return new(
            header[0],
            DocumentType.FromDisplayName(header[1]),
            Day(header[2]),
            Day(header[3]),
            new ReportedStatementPayload
            {
                ScaleNote = "USD ($) $ in Thousands",
                Columns =
                [
                    .. header[5..]
                        .Select(column => column.Split('/'))
                        .Select(column => new ReportedStatementColumn
                        {
                            Label = column[0],
                            PeriodEnd = Day(column[0]),
                            Duration = $"{column[1]} Months Ended",
                            Currency = Statement.Currency,
                            Scale = Statement.Scale,
                        }),
                ],
                Rows = [.. lines[1..].Select(line => Row(line, header.Length - 5))],
            }
        );
    }

    private static ReportedStatementRow Row(string line, int columns)
    {
        var cells = line.Split('|', StringSplitOptions.TrimEntries);
        var tag = cells[0][3..].Split(':');
        return new()
        {
            Depth = cells[0][0] - '0',
            IsAbstract = cells[0][1] == 'A',
            IsTotal = cells[0][1] == 'T',
            Taxonomy = tag[0],
            Concept = tag[1],
            Label = cells[1],
            Values =
                cells[2].Length == 0
                    ? [.. Enumerable.Repeat((decimal?)null, columns)]
                    :
                    [
                        .. cells[2]
                            .Split(' ')
                            .Select(value =>
                                (decimal?)decimal.Parse(value, CultureInfo.InvariantCulture)
                            ),
                    ],
        };
    }

    private static DateOnly Day(string day) => DateOnly.Parse(day, CultureInfo.InvariantCulture);
}
