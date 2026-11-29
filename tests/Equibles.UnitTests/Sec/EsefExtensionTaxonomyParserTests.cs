using System.Text;
using Equibles.Sec.FinancialFacts.BusinessLogic.Parsers;
using FluentAssertions;

namespace Equibles.UnitTests.Sec;

public class EsefExtensionTaxonomyParserTests
{
    private const string Legrand = "http://www.legrandgroup.com";

    private static Dictionary<string, byte[]> LegrandPackage()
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

    // Legrand's capex line sits between IFRS property purchases and IFRS fixed-asset purchases.
    [Fact]
    public void Parse_LegrandPackage_AnchorsItsFixedAssetPurchasesBetweenTheIfrsLines()
    {
        var taxonomy = EsefExtensionTaxonomyParser.Parse(LegrandPackage());

        taxonomy
            .Anchors.Where(anchor => anchor.Name == "AcquisitionActifsImmobilises")
            .Select(anchor => (anchor.Namespace, anchor.IfrsName, anchor.IfrsIsWider))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (
                        Legrand,
                        "PurchaseOfPropertyPlantAndEquipmentIntangibleAssetsOtherThanGoodwillInvestmentPropertyAndOtherNoncurrentAssets",
                        true
                    ),
                    (
                        Legrand,
                        "PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities",
                        false
                    ),
                    (Legrand, "PurchaseOfIntangibleAssetsClassifiedAsInvestingActivities", false),
                }
            );
    }

    [Fact]
    public void Parse_LegrandPackage_ReadsTheEnglishStandardLabel()
    {
        var taxonomy = EsefExtensionTaxonomyParser.Parse(LegrandPackage());

        taxonomy
            .Labels.Should()
            .ContainSingle(label => label.Name == "AcquisitionActifsImmobilises")
            .Which.Should()
            .BeEquivalentTo(
                new
                {
                    Namespace = Legrand,
                    Label = "Purchase of Intangible and Property Plant and Equipement",
                }
            );
    }

    // A filer that publishes absolute addresses for its schema reaches the package through its catalog; an id
    // the schema does not declare resolves to nothing, whatever it looks like.
    [Fact]
    public void Parse_AbsoluteExtensionAddress_ResolvesThroughTheCatalogAndNeverByTheId()
    {
        var files = new Dictionary<string, byte[]>
        {
            ["pkg/META-INF/catalog.xml"] = Encoding.UTF8.GetBytes(
                """
                <catalog xmlns="urn:oasis:names:tc:entity:xmlns:xml:catalog">
                  <rewriteURI uriStartString="http://example.com/tax/" rewritePrefix="../example.com/tax/"/>
                </catalog>
                """
            ),
            ["pkg/example.com/tax/ex.xsd"] = Encoding.UTF8.GetBytes(
                """
                <schema xmlns="http://www.w3.org/2001/XMLSchema" targetNamespace="http://example.com/tax">
                  <element id="ex_Declared" name="CapitalSpend"/>
                </schema>
                """
            ),
            ["pkg/example.com/tax/ex_def.xml"] = Encoding.UTF8.GetBytes(
                """
                <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
                  <link:definitionLink xlink:type="extended" xlink:role="http://example.com/role/Anchoring">
                    <link:loc xlink:type="locator" xlink:label="ifrs" xlink:href="https://xbrl.ifrs.org/taxonomy/2024-03-27/full_ifrs/full_ifrs-cor_2024-03-27.xsd#ifrs-full_PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities"/>
                    <link:loc xlink:type="locator" xlink:label="declared" xlink:href="http://example.com/tax/ex.xsd#ex_Declared"/>
                    <link:loc xlink:type="locator" xlink:label="undeclared" xlink:href="http://example.com/tax/ex.xsd#ex_CapitalSpendTotal"/>
                    <link:definitionArc xlink:type="arc" xlink:arcrole="http://www.esma.europa.eu/xbrl/esef/arcrole/wider-narrower" xlink:from="ifrs" xlink:to="declared"/>
                    <link:definitionArc xlink:type="arc" xlink:arcrole="http://www.esma.europa.eu/xbrl/esef/arcrole/wider-narrower" xlink:from="ifrs" xlink:to="undeclared"/>
                  </link:definitionLink>
                </link:linkbase>
                """
            ),
        };

        var taxonomy = EsefExtensionTaxonomyParser.Parse(files);

        taxonomy
            .Anchors.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new
                {
                    Namespace = "http://example.com/tax",
                    Name = "CapitalSpend",
                    IfrsName = "PurchaseOfPropertyPlantAndEquipmentClassifiedAsInvestingActivities",
                    IfrsIsWider = true,
                }
            );
    }
}
