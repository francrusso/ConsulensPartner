using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CP.Web.Controllers;

/// <summary>
/// I link di tracciamento dei collaboratori: <c>/l/mario-rossi</c> o <c>/l/mario-rossi/prezzi</c>. Contano il clic e
/// portano al negozio con i parametri UTM del collaboratore (<see cref="LinkTracciamento"/>). Pubblici, senza cookie.
/// </summary>
[AllowAnonymous, Route("l/{slug}/{destinazione?}"), EnableRateLimiting(LimitiRichieste.Link)]
public sealed class LinkController(LinkTracciamento link) : Controller
{
    [HttpGet]
    public async Task<IActionResult> Vai(string slug, string? destinazione)
    {
        Response.Headers.CacheControl = "no-store";
        return await link.ClicAsync(slug, destinazione, HttpContext.RequestAborted) is { } url ? Redirect(url) : NotFound();
    }
}
