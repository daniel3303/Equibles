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

    private const string SchneiderFolder =
        "969500A1YF1XUYYXS284-2025-12-31-fr/schneiderelectric.com/xbrl/2025/";

    // Schneider's cash-flow block mixes its own concepts into IFRS totals, with negative weights for add-backs.
    [Fact]
    public void Parse_SchneiderPackage_ReadsTheOperatingCashFlowBlockWithItsFilerConcepts()
    {
        var root = Path.Combine(
            AppContext.BaseDirectory,
            "TestAssets",
            "Esef",
            "schneider-2025-calculation",
            SchneiderFolder
        );
        var files = new Dictionary<string, byte[]>
        {
            [SchneiderFolder + "969500A1YF1XUYYXS284-2025-12-31.xsd"] = File.ReadAllBytes(
                Path.Combine(root, "969500A1YF1XUYYXS284-2025-12-31.xsd")
            ),
            [SchneiderFolder + "969500A1YF1XUYYXS284-2025-12-31_cal.xml"] = File.ReadAllBytes(
                Path.Combine(root, "969500A1YF1XUYYXS284-2025-12-31_cal.xml")
            ),
        };
        const string Schneider = "http://schneiderelectric.com/xbrl/2025";

        var taxonomy = EsefExtensionTaxonomyParser.Parse(files);

        var block = taxonomy
            .Calculations.Where(arc =>
                arc.ParentIsIfrs
                && arc.ParentName == "CashFlowsFromUsedInOperationsBeforeChangesInWorkingCapital"
            )
            .ToList();
        block.Should().HaveCount(11);
        block
            .Where(arc => !arc.ChildIsIfrs)
            .Select(arc => (arc.ChildNamespace, arc.ChildName, arc.Weight))
            .Should()
            .BeEquivalentTo(
                new[]
                {
                    (Schneider, "AdjustmentsForDepreciationOfPropertyPlantAndEquipment", 1m),
                    (
                        Schneider,
                        "AdjustmentsForDepreciationOfIntangibleAssetsOtherThanGoodwill",
                        1m
                    ),
                    (
                        Schneider,
                        "AdjustmentsForImpairmentOfInvestmentsInAssociatesAndJointVentures",
                        -1m
                    ),
                }
            );
        block
            .Should()
            .OnlyContain(arc =>
                arc.Role == "http://schneiderelectric.com/xbrl/2025/roles/EtatDesFluxDeTresorerie"
            );
    }

    // A prohibiting arc removes the arc it names in the same role and is never output itself.
    [Fact]
    public void Parse_ProhibitedArc_RemovesTheArcItNames()
    {
        var taxonomy = EsefExtensionTaxonomyParser.Parse(
            Calculation(
                """
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="a" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="b" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="a" use="prohibited" weight="1"/>
                """
            )
        );

        taxonomy.Calculations.Should().ContainSingle().Which.ChildName.Should().Be("PartB");
    }

    // The same pair stated twice with the same weight is one arc; with two weights it is ambiguous and dropped.
    [Fact]
    public void Parse_RepeatedArcs_CollapseOrDropWhenTheWeightsConflict()
    {
        var taxonomy = EsefExtensionTaxonomyParser.Parse(
            Calculation(
                """
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="a" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="a" weight="1.0"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="b" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="b" weight="-1"/>
                """
            )
        );

        taxonomy
            .Calculations.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(new { ChildName = "PartA", Weight = 1m });
    }

    [Fact]
    public void Parse_Calculation2023ArcroleAndUnusableArcs_KeepsOnlyTheUsableArc()
    {
        var taxonomy = EsefExtensionTaxonomyParser.Parse(
            Calculation(
                """
                <link:calculationArc xlink:type="arc" xlink:arcrole="https://xbrl.org/2023/arcrole/summation-item" xlink:from="total" xlink:to="a" weight="-1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://example.com/arcrole/other" xlink:from="total" xlink:to="b" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="missing" weight="1"/>
                <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="b" weight="lots"/>
                """
            )
        );

        taxonomy
            .Calculations.Should()
            .ContainSingle()
            .Which.Should()
            .BeEquivalentTo(
                new
                {
                    Role = "http://example.com/role/Totals",
                    ParentName = "Total",
                    ParentIsIfrs = false,
                    ChildName = "PartA",
                    Weight = -1m,
                }
            );
    }

    [Theory]
    [InlineData("1.5", "", true)]
    [InlineData("1", "", false)]
    [InlineData("invalid", "", false)]
    [InlineData("2", "prohibited", false)]
    public void Parse_PresentationNeedsAnUnambiguousProfitOrLossSection(
        string order,
        string use,
        bool accepted
    )
    {
        var files = Calculation(
            """
            <link:calculationArc xlink:type="arc" xlink:arcrole="http://www.xbrl.org/2003/arcrole/summation-item" xlink:from="total" xlink:to="a" weight="1"/>
            """
        );
        files["pkg/ex_pre.xml"] = Encoding.UTF8.GetBytes(
            $"""
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              <link:presentationLink xlink:role="urn:income">
                <link:loc xlink:label="root" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_IncomeStatementAbstract"/>
                <link:loc xlink:label="section" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_ProfitLossAbstract"/>
                <link:loc xlink:label="earnings" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_ProfitLoss"/>
                <link:loc xlink:label="a" xlink:href="ex.xsd#ex_PartA"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="root" xlink:to="section"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="a" order="1"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="earnings" order="{order}" use="{use}"/>
              </link:presentationLink>
            </link:linkbase>
            """
        );

        var taxonomy = EsefExtensionTaxonomyParser.Parse(files);
        if (accepted)
        {
            taxonomy
                .IncomeLines.Select(line => line.Name)
                .Should()
                .Equal("ProfitLossAbstract", "PartA", "ProfitLoss");

            // A file that cannot be read may prohibit an arc, so it takes the order with it and nothing else.
            files["pkg/ex_other.xml"] = Encoding.UTF8.GetBytes("<link:linkbase");
            var partial = EsefExtensionTaxonomyParser.Parse(files);
            partial.IncomeLines.Should().BeEmpty();
            partial.Calculations.Should().BeEquivalentTo(taxonomy.Calculations);
        }
        else
            taxonomy.IncomeLines.Should().BeEmpty();
    }

    // Most reports hang their lines straight under the heading of the statement, with no profit or loss section, and
    // may open with the profit or repeat it below its attribution. A statement of comprehensive income opens with it too.
    [Theory]
    [InlineData("IncomeStatementAbstract")]
    [InlineData("StatementOfComprehensiveIncomeAbstract")]
    [InlineData("IncomeStatementAbstract", "ProfitLoss")]
    public void Parse_LinesStraightUnderTheHeading_StopAtTheProfitAndItsAttribution(
        string heading,
        params string[] opening
    )
    {
        string[] concepts =
        [
            .. opening,
            "Revenue",
            "ex_PartA",
            "ProfitLoss",
            "ProfitLossAttributableToOwnersOfParent",
            "ProfitLoss",
            "OtherComprehensiveIncome",
            "ComprehensiveIncome",
            "BasicEarningsLossPerShare",
        ];
        var files = Calculation("");
        files["pkg/ex_pre.xml"] = Encoding.UTF8.GetBytes(
            $"""
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              {Role("urn:income", heading, concepts)}
              {Role(
                "urn:comprehensive",
                "StatementOfComprehensiveIncomeAbstract",
                "ProfitLoss",
                "ex_PartB",
                "ComprehensiveIncome"
            )}
            </link:linkbase>
            """
        );

        EsefExtensionTaxonomyParser
            .Parse(files)
            .IncomeLines.Select(line => line.Name)
            .Should()
            .Equal(
                "Revenue",
                "PartA",
                "ProfitLoss",
                "ProfitLossAttributableToOwnersOfParent",
                "BasicEarningsLossPerShare"
            );
    }

    // Two income statements of one length that differ leave it unproven which one the group presents.
    [Fact]
    public void Parse_TwoDifferentIncomeStatementsOfOneLength_GivesNoLines()
    {
        var files = Calculation("");
        files["pkg/ex_pre.xml"] = Encoding.UTF8.GetBytes(
            $"""
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              {Role("urn:one", "IncomeStatementAbstract", "Revenue", "ex_PartA", "ProfitLoss")}
              {Role("urn:two", "IncomeStatementAbstract", "Revenue", "ex_PartB", "ProfitLoss")}
            </link:linkbase>
            """
        );

        EsefExtensionTaxonomyParser.Parse(files).IncomeLines.Should().BeEmpty();
    }

    private static string Role(string role, string heading, params string[] concepts)
    {
        static string Address(string concept) =>
            concept.StartsWith("ex_", StringComparison.Ordinal)
                ? $"ex.xsd#{concept}"
                : $"https://xbrl.ifrs.org/t.xsd#ifrs-full_{concept}";
        var rows = concepts.Select(
            (concept, index) =>
                $"""
                    <link:loc xlink:label="row{index}" xlink:href="{Address(concept)}"/>
                    <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="root" xlink:to="row{index}" order="{index
                        + 1}"/>
                    """
        );
        return $"""
            <link:presentationLink xlink:role="{role}">
              <link:loc xlink:label="root" xlink:href="{Address(heading)}"/>
              {string.Concat(rows)}
            </link:presentationLink>
            """;
    }

    // The stored figure keeps the sign of the XBRL fact, so a loss of 89 under "Impairment reversal (loss)" would read
    // as a gain.
    [Theory]
    [InlineData(true, "Impairment loss (reversal)")]
    [InlineData(false, null)]
    public void Parse_NegatedPreferredLabel_IsNeverTheLineLabel(bool hasStandard, string expected)
    {
        var standard = hasStandard
            ? """
                <link:label xlink:label="text" xlink:role="http://www.xbrl.org/2003/role/label" xml:lang="en">Impairment loss (reversal)</link:label>
                """
            : "";
        var files = Calculation("");
        files["pkg/ex_pre.xml"] = Encoding.UTF8.GetBytes(
            $"""
            <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
              <link:presentationLink xlink:role="urn:income">
                <link:loc xlink:label="root" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_IncomeStatementAbstract"/>
                <link:loc xlink:label="section" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_ProfitLossAbstract"/>
                <link:loc xlink:label="earnings" xlink:href="https://xbrl.ifrs.org/t.xsd#ifrs-full_ProfitLoss"/>
                <link:loc xlink:label="a" xlink:href="ex.xsd#ex_PartA"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="root" xlink:to="section"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="a" order="1" preferredLabel="http://www.xbrl.org/2009/role/negatedLabel"/>
                <link:presentationArc xlink:arcrole="http://www.xbrl.org/2003/arcrole/parent-child" xlink:from="section" xlink:to="earnings" order="2"/>
              </link:presentationLink>
              <link:labelLink>
                <link:loc xlink:label="a" xlink:href="ex.xsd#ex_PartA"/>
                <link:label xlink:label="text" xlink:role="http://www.xbrl.org/2009/role/negatedLabel" xml:lang="en">Impairment reversal (loss)</link:label>
                {standard}
                <link:labelArc xlink:from="a" xlink:to="text"/>
              </link:labelLink>
            </link:linkbase>
            """
        );

        EsefExtensionTaxonomyParser
            .Parse(files)
            .IncomeLines.Single(line => line.Name == "PartA")
            .Label.Should()
            .Be(expected);
    }

    // A filer total over two filer parts, in one calculation link.
    private static Dictionary<string, byte[]> Calculation(string arcs) =>
        new()
        {
            ["pkg/ex.xsd"] = Encoding.UTF8.GetBytes(
                """
                <schema xmlns="http://www.w3.org/2001/XMLSchema" targetNamespace="http://example.com/tax">
                  <element id="ex_Total" name="Total"/>
                  <element id="ex_PartA" name="PartA"/>
                  <element id="ex_PartB" name="PartB"/>
                </schema>
                """
            ),
            ["pkg/ex_cal.xml"] = Encoding.UTF8.GetBytes(
                $"""
                <link:linkbase xmlns:link="http://www.xbrl.org/2003/linkbase" xmlns:xlink="http://www.w3.org/1999/xlink">
                  <link:calculationLink xlink:type="extended" xlink:role="http://example.com/role/Totals">
                    <link:loc xlink:type="locator" xlink:label="total" xlink:href="ex.xsd#ex_Total"/>
                    <link:loc xlink:type="locator" xlink:label="a" xlink:href="ex.xsd#ex_PartA"/>
                    <link:loc xlink:type="locator" xlink:label="b" xlink:href="ex.xsd#ex_PartB"/>
                    <link:loc xlink:type="locator" xlink:label="missing" xlink:href="ex.xsd#ex_Nowhere"/>
                    {arcs}
                  </link:calculationLink>
                </link:linkbase>
                """
            ),
        };
}
