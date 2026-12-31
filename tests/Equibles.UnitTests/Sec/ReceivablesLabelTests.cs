using Equibles.Sec.FinancialFacts.Data.Statements;

namespace Equibles.UnitTests.Sec;

/// <summary>
/// What a balance sheet label says about receivables. The labels are the filings' own (Q3 2026 unless a case says
/// otherwise); a case marked made up covers a wording none of the recorded sheets has.
/// </summary>
public class ReceivablesLabelTests
{
    [Theory]
    [InlineData("Accounts receivable, net")]
    [InlineData("Account Receivables")]
    [InlineData("Accounts and notes receivable, net")]
    [InlineData("Accounts and notes receivable-trade, net")]
    [InlineData("Accounts, notes and other receivables – net (Note 6)")]
    [InlineData("Accounts and Other Receivables, Net, Current")]
    [InlineData(
        "Accounts receivable and other receivables, net of allowance for credit loss of $559"
    )]
    [InlineData("Accounts and Financing Receivable, after Allowance for Credit Loss, Current")]
    [InlineData("Accounts receivable, less allowances of $38 and $40, respectively")]
    [InlineData(
        "Accounts Receivable (net of allowances of $5,310 and $2,983 at September 30, 2026)"
    )]
    [InlineData("Total accounts receivable")]
    [InlineData("Trade and other receivables, net (note 3)")]
    [InlineData("Trade receivables and unbilled revenues")]
    [InlineData("Accounts receivable and other")]
    [InlineData("Receivables from customers")]
    [InlineData("Trade accounts and financing receivables, net")]
    [InlineData("Trade and notes receivables, net of allowance of $25 and $31")]
    // Made up: a customer item beside loans.
    [InlineData("Customer and loan receivables")]
    public void IsLine_AccountsTradeOrCustomerReceivables_IsTrue(string label)
    {
        ReceivablesLabel.IsLine(label).Should().BeTrue();
    }

    [Theory]
    [InlineData("Note receivable, current portion, net of discount")]
    [InlineData("Loan receivable")]
    [InlineData("Bank interest receivable")]
    [InlineData("Due from Sponsor")]
    [InlineData("Related party receivable")]
    [InlineData("Receivables from related parties")]
    [InlineData("Accounts receivable from related parties")]
    [InlineData("Accounts receivable - related parties")]
    // Made up: customers may owe loans, notes or interest too.
    [InlineData("Loans receivable from customers")]
    [InlineData("Loans receivable from trade accounts")]
    [InlineData("Notes receivable - trade")]
    [InlineData("Trade loans and notes receivable")]
    [InlineData("Interest receivable from customers and others")]
    // A party a parenthesis names stays, even beside a figure (NuScale) or a note reference (made up).
    [InlineData("Accounts and other receivables, net (2025 - $5,452 from related party)")]
    [InlineData("Accounts receivable (related parties, Note 7)")]
    // Made up: the party stands alone in a parenthesis, or after the allowance.
    [InlineData("Accounts receivable (related party)")]
    [InlineData("Accounts receivable, net of allowance of $5 - related party")]
    [InlineData("Other receivables, net")]
    [InlineData("Other accounts receivable")]
    [InlineData("Accounts receivable, other")]
    [InlineData("Accounts receivable – other, net")]
    [InlineData("Purchased receivables, net")]
    [InlineData("Rents receivable, net")]
    [InlineData("Tenant and other receivables, net")]
    [InlineData("Accounts receivable - tenants, net")]
    [InlineData("Non-real estate loans receivable - net")]
    [InlineData("Receivables from non-customers")]
    [InlineData("Prepaid expenses and other receivables - related parties")]
    [InlineData("Accounts receivable and other current assets (Note 5)")]
    [InlineData("Accounts receivable, prepaids and other assets, net")]
    // Made up: only employees owe it, and taxes are no trade receivable.
    [InlineData("Accounts receivable from employees")]
    [InlineData("Income taxes receivable")]
    [InlineData(null)]
    public void IsLine_AnotherKindPartyOrAsset_IsFalse(string label)
    {
        ReceivablesLabel.IsLine(label).Should().BeFalse();
    }

    [Theory]
    [InlineData("Receivables", true)]
    [InlineData("Receivables, net", true)]
    [InlineData("Total receivables, net", true)]
    [InlineData("Receivables – net of allowances of $101 and $103", true)]
    [InlineData("Receivables — Net of Allowance for Uncollectible Accounts of $17,205", true)]
    [InlineData("Receivables (net of allowance for doubtful accounts)", true)]
    [InlineData("Receivables from sales of ether", false)]
    [InlineData("Tenant receivables", false)]
    [InlineData("Accounts receivable", false)]
    public void IsBare_NothingButNetOrAllowanceWording_IsTrue(string label, bool expected)
    {
        ReceivablesLabel.IsBare(label).Should().Be(expected);
    }

    [Theory]
    [InlineData("Securitized accounts receivable, restricted", true)]
    [InlineData("Accounts receivable, related party, First America Metal Corp.", true)]
    [InlineData("Receivable from Employees and Related Parties", false)]
    [InlineData("Other accounts receivable and prepaid expenses", false)]
    [InlineData("PEO unbilled receivables, net of advance collections", false)]
    [InlineData("Customer loans receivable, current", false)]
    [InlineData("Allowance for doubtful accounts", false)]
    public void NamesAccounts_WhoeverOwesThem_IsTrue(string label, bool expected)
    {
        ReceivablesLabel.NamesAccounts(label).Should().Be(expected);
    }

    [Theory]
    [InlineData("Loans held for sale, at fair value", true)]
    [InlineData("Mortgage notes receivable, net", true)]
    [InlineData("Straight-line rent receivables, net", true)]
    [InlineData("Loans and income tax receivables", true)]
    [InlineData("Taxes and other receivables", true)]
    [InlineData("Income tax receivable", false)]
    [InlineData("Corporate tax and other current taxes receivable", false)]
    [InlineData("Income tax receivable and prepaid income taxes", false)]
    [InlineData("Deferred tax assets, net (Note 8)", false)]
    [InlineData(
        "Unbilled work in progress, net of allowance for credit losses of $5 and $8",
        false
    )]
    [InlineData("Deferred loan costs, net", false)]
    [InlineData("Investments in US treasury notes", false)]
    public void NamesLending_AReceivableNoteOrLoan_IsTrueButForTaxes(string label, bool expected)
    {
        ReceivablesLabel.NamesLending(label).Should().Be(expected);
    }

    // Made up: unbounded, the patterns take minutes over a label this long that names no receivable.
    [Fact]
    public void IsLine_ALabelFarLongerThanAnyFiled_ReadsItsNameAtOnce()
    {
        var words = string.Concat(Enumerable.Repeat("accounts (net trade ", 50_000));
        var read = () =>
        {
            ReceivablesLabel.IsLine(words).Should().BeFalse();
            ReceivablesLabel.NamesLending(words).Should().BeFalse();
            ReceivablesLabel.IsLine("Accounts receivable, net, " + words).Should().BeTrue();
        };

        read.ExecutionTime().Should().BeLessThan(TimeSpan.FromSeconds(10));
    }
}
