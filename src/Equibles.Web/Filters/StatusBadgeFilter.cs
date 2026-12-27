using Equibles.Errors.Repositories;
using Equibles.Web.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.EntityFrameworkCore;

namespace Equibles.Web.Filters;

public class StatusBadgeFilter : IAsyncActionFilter
{
    private readonly ErrorRepository _errorRepository;
    private readonly IConfiguration _configuration;
    private readonly ILogger<StatusBadgeFilter> _logger;

    public StatusBadgeFilter(
        ErrorRepository errorRepository,
        IConfiguration configuration,
        ILogger<StatusBadgeFilter> logger
    )
    {
        _errorRepository = errorRepository;
        _configuration = configuration;
        _logger = logger;
    }

    public async Task OnActionExecutionAsync(
        ActionExecutingContext context,
        ActionExecutionDelegate next
    )
    {
        if (context.Controller is Controller controller)
        {
            // Every page runs this, the status page included, so a slow database must only cost the
            // badge its errors, never the page, and the count stops where the badge does.
            var unseenErrors = await BoundedRead.OrDefault(
                "unseen errors",
                token =>
                    _errorRepository
                        .GetUnseen()
                        .Take(StatusCountService.UnseenErrorLimit)
                        .CountAsync(token),
                BoundedRead.DefaultTimeout,
                _logger,
                context.HttpContext.RequestAborted
            );

            var warnings = 0;
            if (string.IsNullOrEmpty(_configuration["Sec:ContactEmail"]))
                warnings++;
            if (string.IsNullOrEmpty(_configuration["McpApiKey"]))
                warnings++;
            if (string.IsNullOrEmpty(_configuration["Finra:ClientId"]))
                warnings++;
            if (string.IsNullOrEmpty(_configuration["Fred:ApiKey"]))
                warnings++;
            var embeddingEnabled = _configuration.GetValue<bool>("Embedding:Enabled");
            if (!embeddingEnabled || string.IsNullOrEmpty(_configuration["Embedding:BaseUrl"]))
                warnings++;

            controller.ViewData["StatusBadgeCount"] = unseenErrors + warnings;
        }

        await next();
    }
}
