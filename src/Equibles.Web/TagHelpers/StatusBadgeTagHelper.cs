using Equibles.Web.Services;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace Equibles.Web.TagHelpers;

[HtmlTargetElement("status-badge", TagStructure = TagStructure.WithoutEndTag)]
public class StatusBadgeTagHelper : TagHelper
{
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; }

    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        if (ViewContext.ViewData["StatusBadgeCount"] is not int count || count <= 0)
        {
            output.SuppressOutput();
            return;
        }

        // StatusBadgeFilter stops counting errors at the limit, so past it only "more than" is known.
        var cap = StatusCountService.UnseenErrorLimit - 1;
        var text = count > cap ? $"{cap}+" : count.ToString();

        output.TagName = "span";
        output.TagMode = TagMode.StartTagAndEndTag;
        output.Attributes.SetAttribute("class", "badge badge-warning badge-xs");
        output.Attributes.SetAttribute("aria-label", $"{text} status alerts");
        output.Content.SetContent(text);
    }
}
