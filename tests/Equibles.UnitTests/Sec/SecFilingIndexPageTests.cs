using Equibles.Sec.BusinessLogic;
using FluentAssertions;
using Xunit;

namespace Equibles.UnitTests.Sec;

// Driven by EDGAR index pages recorded 2026-11-29 (Sec/Fixtures/README.md).
public class SecFilingIndexPageTests
{
    [Fact]
    public void A_10K_index_lists_each_document_with_the_type_the_filer_gave_it()
    {
        var documents = SecFilingIndexPage.Documents(
            Fixture("edgar-index-miller-industries-10k-0001104659-26-023486.htm")
        );

        documents
            .Select(document => document.Type)
            .Should()
            .StartWith(
                new[] { "10-K", "EX-21", "EX-23.1", "EX-31.1", "EX-31.2", "EX-32.1", "EX-32.2" }
            )
            .And.NotContain("EX-101.SCH", "the XBRL data files are a separate table");
        // The inline XBRL form links through the viewer; the file is still its own name.
        documents[0].FileName.Should().Be("mlr-20251231x10k.htm");
        documents[1]
            .Should()
            .Be(new SecFilingIndexDocument("2", "EX-21", "mlr-20251231xex21.htm", "EX-21"));
    }

    [Fact]
    public void A_20F_index_names_its_subsidiary_list_exhibit()
    {
        var documents = SecFilingIndexPage.Documents(
            Fixture("edgar-index-sk-telecom-20f-0001193125-26-188763.htm")
        );

        documents
            .Should()
            .ContainSingle(document => document.Type == "EX-8.1")
            .Which.FileName.Should()
            .Be("d78252dex81.htm");
    }

    [Fact]
    public void A_page_without_the_documents_table_lists_nothing()
    {
        SecFilingIndexPage
            .Documents("<html><body><p>Not found</p></body></html>")
            .Should()
            .BeEmpty();
        SecFilingIndexPage.Documents(null).Should().BeEmpty();
    }

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Sec", "Fixtures", name));
}
