using Equibles.Sec.Data.Models;

namespace Equibles.UnitTests.Sec;

public class DocumentTypeTests
{
    [Theory]
    [InlineData("TenK")]
    [InlineData("TenQ")]
    [InlineData("EightK")]
    [InlineData("FormFour")]
    [InlineData("FormFive")]
    [InlineData("TwentyFa")]
    [InlineData("Def14A")]
    public void FromValue_ReturnsCorrectType(string value)
    {
        var result = DocumentType.FromValue(value);

        result.Should().NotBeNull();
        result.Value.Should().Be(value);
    }

    [Theory]
    [InlineData("tenk", "TenK")]
    [InlineData("TENK", "TenK")]
    [InlineData("eightk", "EightK")]
    public void FromValue_IsCaseInsensitive(string input, string expectedValue)
    {
        var result = DocumentType.FromValue(input);

        result.Should().NotBeNull();
        result.Value.Should().Be(expectedValue);
    }

    [Fact]
    public void FromValue_UnknownValue_ReturnsNull()
    {
        var result = DocumentType.FromValue("NonExistent");

        result.Should().BeNull();
    }

    [Theory]
    [InlineData("10-K", "TenK")]
    [InlineData("8-K", "EightK")]
    [InlineData("10-Q", "TenQ")]
    [InlineData("20-F", "TwentyF")]
    [InlineData("6-K", "SixK")]
    [InlineData("40-F", "FortyF")]
    [InlineData("20-F/A", "TwentyFa")]
    [InlineData("6-K/A", "SixKa")]
    [InlineData("40-F/A", "FortyFa")]
    [InlineData("4", "FormFour")]
    [InlineData("3", "FormThree")]
    [InlineData("5", "FormFive")]
    [InlineData("4/A", "FormFourA")]
    [InlineData("3/A", "FormThreeA")]
    [InlineData("5/A", "FormFiveA")]
    [InlineData("D", "FormD")]
    [InlineData("D/A", "FormDa")]
    [InlineData("N-CEN", "NCen")]
    [InlineData("N-CEN/A", "NCenA")]
    [InlineData("NPORT-P", "NportP")]
    [InlineData("NPORT-P/A", "NportPa")]
    [InlineData("N-CSR", "NCsr")]
    [InlineData("N-CSR/A", "NCsrA")]
    [InlineData("N-CSRS", "NCsrs")]
    [InlineData("N-CSRS/A", "NCsrsA")]
    [InlineData("25", "Form25")]
    [InlineData("25/A", "Form25A")]
    [InlineData("15-12B", "Form15Section12B")]
    [InlineData("15-12B/A", "Form15Section12Ba")]
    [InlineData("15-12G", "Form15Section12G")]
    [InlineData("15-12G/A", "Form15Section12Ga")]
    [InlineData("15-15D", "Form15Section15D")]
    [InlineData("15-15D/A", "Form15Section15Da")]
    [InlineData("DEF 14A", "Def14A")]
    public void FromDisplayName_ReturnsCorrectType(string displayName, string expectedValue)
    {
        var result = DocumentType.FromDisplayName(displayName);

        result.Should().NotBeNull();
        result.Value.Should().Be(expectedValue);
    }

    [Theory]
    [InlineData("10-k", "TenK")]
    [InlineData("8-K/a", "EightKa")]
    public void FromDisplayName_IsCaseInsensitive(string input, string expectedValue)
    {
        var result = DocumentType.FromDisplayName(input);

        result.Should().NotBeNull();
        result.Value.Should().Be(expectedValue);
    }

    [Fact]
    public void FromDisplayName_UnknownDisplayName_ReturnsNull()
    {
        var result = DocumentType.FromDisplayName("99-Z");

        result.Should().BeNull();
    }

    [Fact]
    public void GetAll_ContainsAllBuiltInTypes()
    {
        var all = DocumentType.GetAll().ToList();

        all.Should()
            .Contain(
                new[]
                {
                    DocumentType.TenK,
                    DocumentType.TenQ,
                    DocumentType.EightK,
                    DocumentType.TenKa,
                    DocumentType.TenQa,
                    DocumentType.EightKa,
                    DocumentType.TwentyF,
                    DocumentType.SixK,
                    DocumentType.FortyF,
                    DocumentType.TwentyFa,
                    DocumentType.SixKa,
                    DocumentType.FortyFa,
                    DocumentType.FormFour,
                    DocumentType.FormThree,
                    DocumentType.FormFive,
                    DocumentType.FormFourA,
                    DocumentType.FormThreeA,
                    DocumentType.FormFiveA,
                    DocumentType.Form144,
                    DocumentType.FormD,
                    DocumentType.FormDa,
                    DocumentType.NCen,
                    DocumentType.NCenA,
                    DocumentType.NportP,
                    DocumentType.NportPa,
                    DocumentType.Def14A,
                    DocumentType.Other,
                }
            );
    }

    [Fact]
    public void ToString_ReturnsDisplayName()
    {
        DocumentType.TenK.ToString().Should().Be("10-K");
        DocumentType.EightK.ToString().Should().Be("8-K");
        DocumentType.FormFour.ToString().Should().Be("4");
        DocumentType.FormFiveA.ToString().Should().Be("5/A");
        DocumentType.Other.ToString().Should().Be("Other");
    }

    [Fact]
    public void Equality_SameValueTypes_AreEqual()
    {
        var type = DocumentType.FromValue("TenK");

        type.Should().Be(DocumentType.TenK);
        type.Equals(DocumentType.TenK).Should().BeTrue();
        type.GetHashCode().Should().Be(DocumentType.TenK.GetHashCode());
    }

    [Fact]
    public void Equality_DifferentTypes_AreNotEqual()
    {
        DocumentType.TenK.Should().NotBe(DocumentType.TenQ);
        DocumentType.TenK.Equals(DocumentType.TenQ).Should().BeFalse();
    }

    [Fact]
    public void Equals_NonDocumentTypeObject_ReturnsFalseViaTypeCheck()
    {
        // Equals is overridden as `obj is DocumentType other && Value == other.Value`.
        // The Value-mismatch branch is pinned by `Equality_DifferentTypes_AreNotEqual`,
        // but the `obj is DocumentType` false leg (where obj is null or a foreign type)
        // wasn't pinned. A refactor that swapped the pattern for a direct
        // `((DocumentType)obj).Value == Value` would NRE on null and InvalidCast on
        // foreign types — both as runtime errors instead of a clean false. Pin the
        // type-check leg so the regression fails at unit-test time.
        DocumentType.TenK.Equals(null).Should().BeFalse();
        DocumentType.TenK.Equals("TenK").Should().BeFalse();
    }

    [Fact]
#pragma warning disable CS1718 // Intentional: testing custom == and != operators
    public void Operators_EqualityAndInequality_Work()
    {
        (DocumentType.TenK == DocumentType.TenK).Should().BeTrue();
        (DocumentType.TenK != DocumentType.TenQ).Should().BeTrue();
        (DocumentType.TenK == DocumentType.TenQ).Should().BeFalse();
        (DocumentType.TenK != DocumentType.TenK).Should().BeFalse();
    }
#pragma warning restore CS1718

    [Fact]
    public void Register_AddsNewType_FoundByFromValueAndFromDisplayName()
    {
        var custom = new DocumentType("CustomFiling", "CUSTOM-1");

        DocumentType.Register(custom);

        DocumentType.FromValue("CustomFiling").Should().Be(custom);
        DocumentType.FromDisplayName("CUSTOM-1").Should().Be(custom);
    }

    [Fact]
    public void Constructor_OmittedDisplayName_DefaultsToValue()
    {
        // The ctor's `displayName ?? value` fallback lets callers register a
        // wire-style DocumentType where the human-facing label is the same as
        // the stable internal Value. Every built-in static instance passes an
        // explicit displayName, so the fallback is only exercised via the
        // public single-arg ctor. Pin it so a refactor that drops the
        // `?? value` (e.g. requiring displayName non-null) breaks here
        // rather than producing a DocumentType with a null DisplayName that
        // ToString() and the AllByDisplayName registration would later trip on.
        var custom = new DocumentType("WireOnly");

        custom.DisplayName.Should().Be("WireOnly");
    }

    // Both registries are hand-maintained lists, and a type added to one but not the other is reachable
    // by its stored value and invisible by its name: a caller that only resolves the display name, as
    // the financial-facts tool does, answers "unknown form" for a type the store holds. EsefAnnualReport
    // shipped that way.
    [Fact]
    public void EveryTypeIsReachableByItsDisplayName()
    {
        var unreachable = DocumentType
            .GetAll()
            .Where(type => DocumentType.FromDisplayName(type.DisplayName) == null)
            .Select(type => type.Value)
            .ToList();

        unreachable.Should().BeEmpty();
    }
}
