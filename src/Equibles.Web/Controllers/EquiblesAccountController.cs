using Equibles.EquiblesApi.BusinessLogic;
using Equibles.Integrations.EquiblesApi;
using Equibles.Integrations.EquiblesApi.Configuration;
using Equibles.Integrations.EquiblesApi.Models;
using Equibles.Web.Controllers.Abstract;
using Equibles.Web.FlashMessage.Contracts;
using Equibles.Web.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Options;

namespace Equibles.Web.Controllers;

// Connects the install to an Equibles account with a device code: the page shows a code, the user approves it on
// equibles.com, and the page's poll stores the access the worker's price sync then uses.
public class EquiblesAccountController : BaseController
{
    private readonly EquiblesAccountConnectionManager _connectionManager;
    private readonly EquiblesApiOptions _options;
    private readonly IFlashMessage _flashMessage;

    public EquiblesAccountController(
        EquiblesAccountConnectionManager connectionManager,
        IOptions<EquiblesApiOptions> options,
        IFlashMessage flashMessage,
        ILogger<EquiblesAccountController> logger
    )
        : base(logger)
    {
        _connectionManager = connectionManager;
        _options = options.Value;
        _flashMessage = flashMessage;
    }

    public override void OnActionExecuting(ActionExecutingContext context)
    {
        base.OnActionExecuting(context);
        ViewData["Menu"] = "Status";
        ViewData["Title"] = "Equibles account";
    }

    [HttpGet]
    public async Task<IActionResult> Index(CancellationToken cancellationToken) =>
        View(
            new EquiblesAccountViewModel
            {
                Enabled = _options.Enabled,
                ApiKeyConfigured = !string.IsNullOrEmpty(_options.ApiKey),
                AccountBaseUrl = _options.AccountBaseUrl,
                Connection = await _connectionManager.Get(cancellationToken),
            }
        );

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Connect(CancellationToken cancellationToken)
    {
        try
        {
            await _connectionManager.StartSignIn(cancellationToken);
        }
        catch (Exception exception)
            when (exception is EquiblesApiException or HttpRequestException or TaskCanceledException
            )
        {
            Logger.LogWarning(exception, "Equibles account sign-in could not start");
            _flashMessage.Error(
                $"Could not reach {_options.AccountBaseUrl} to start the sign-in. Try again later."
            );
        }
        return RedirectToAction(nameof(Index));
    }

    // The page calls this every few seconds while a code waits; each call asks the account server once.
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Poll(CancellationToken cancellationToken)
    {
        DeviceSignInStatus? status;
        try
        {
            status = await _connectionManager.CompleteSignIn(cancellationToken);
        }
        catch (Exception exception)
            when (exception is HttpRequestException or TaskCanceledException)
        {
            Logger.LogWarning(exception, "Equibles account sign-in poll failed");
            status = DeviceSignInStatus.Pending;
        }
        if (status == DeviceSignInStatus.Denied)
            _flashMessage.Error("The sign-in was denied on your Equibles account.");
        else if (status == DeviceSignInStatus.Expired)
            _flashMessage.Error(
                "The code expired before it was approved. Connect again for a new one."
            );
        else if (status == DeviceSignInStatus.Approved)
            _flashMessage.Success(
                "Connected. The price sync uses your Equibles account from its next run."
            );
        return Json(new { status = (status ?? DeviceSignInStatus.Expired).ToString() });
    }

    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> Disconnect(CancellationToken cancellationToken)
    {
        await _connectionManager.Disconnect(cancellationToken);
        _flashMessage.Success(
            "Disconnected. To revoke this install's access on your account too, remove it under AI assistants in your Equibles dashboard."
        );
        return RedirectToAction(nameof(Index));
    }
}
