using System.Text.Encodings.Web;
using Equibles.Web.TagHelpers;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Equibles.UnitTests.Web;

public class StatusBadgeTagHelperCapTests
{
    // The filter stops counting at the limit, so a larger badge must not claim an exact number.
    [Theory]
    [InlineData(999, "999")]
    [InlineData(1000, "999+")]
    [InlineData(1005, "999+")]
    public void Process_PastTheCountingLimit_ShowsMoreThan(int count, string expected)
    {
        var viewData = new ViewDataDictionary(
            new EmptyModelMetadataProvider(),
            new ModelStateDictionary()
        )
        {
            ["StatusBadgeCount"] = count,
        };
        var sut = new StatusBadgeTagHelper
        {
            ViewContext = new ViewContext { ViewData = viewData },
        };
        var context = new TagHelperContext(
            new TagHelperAttributeList(),
            new Dictionary<object, object>(),
            "test-id"
        );
        var output = new TagHelperOutput(
            "status-badge",
            new TagHelperAttributeList(),
            (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent())
        );

        sut.Process(context, output);

        // GetContent returns the HTML-encoded text, where "+" is written as its entity.
        output.Content.GetContent().Should().Be(HtmlEncoder.Default.Encode(expected));
        output.Attributes["aria-label"].Value.Should().Be($"{expected} status alerts");
    }
}
