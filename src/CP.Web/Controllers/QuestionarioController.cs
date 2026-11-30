using CP.Domain.Common;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Cors;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace CP.Web.Controllers;

/// <summary>Le risposte del questionario, come le manda lo script della landing.</summary>
public sealed record RisposteQuestionario(string? Code, string? Need, string? Selection);

/// <summary>
/// Servizio pubblico del questionario Revolut (decisione 8), chiamato dallo script <c>/js/questionario-revolut.js</c> che la
/// landing del negozio incorpora. Accetta richieste solo dalle origini della landing (CORS, <c>Questionario:Origini</c>) e
/// poche richieste per indirizzo. Risponde con la prova da mettere nel carrello: carrello, codice e checkout li fa poi lo
/// script con le Store API di WooCommerce, nella pagina del negozio.
/// </summary>
[AllowAnonymous, IgnoreAntiforgeryToken, ApiController, Route("api/questionario-revolut")]
[EnableCors(Questionario.Cors), EnableRateLimiting(LimitiRichieste.Questionario)]
public sealed class QuestionarioController(ServizioCampagne campagne) : ControllerBase
{
    [HttpPost]
    public async Task<IActionResult> Rispondi([FromBody] RisposteQuestionario risposte)
    {
        Response.Headers.CacheControl = "no-store";
        try
        {
            var e = await campagne.QuestionarioAsync(risposte.Code, risposte.Need, risposte.Selection, HttpContext.RequestAborted);
            return Ok(new
            {
                assistance = e.Assistenza, message = e.Messaggio, productId = e.Prodotto, code = e.Assistenza ? null : e.Codice,
                months = e.Mesi, regimeTitle = e.Regime, opening = e.Apertura,
            });
        }
        catch (DomainException ex) { return BadRequest(new { message = ex.Message }); }
    }
}

/// <summary>Origini ammesse per il questionario: <c>Questionario:Origini</c>, altrimenti quella del negozio (<c>WooCommerce:Url</c>).</summary>
public static class Questionario
{
    public const string Cors = "QuestionarioLanding";

    public static string[] Origini(IConfiguration config)
    {
        var configurate = config.GetSection("Questionario:Origini").Get<string[]>() ?? [];
        var origini = configurate.Length > 0 ? configurate
            : Uri.TryCreate(config["WooCommerce:Url"], UriKind.Absolute, out var negozio) ? [negozio.GetLeftPart(UriPartial.Authority)] : [];
        return origini.Select(o => o.Trim().TrimEnd('/')).Where(o => o.Length > 0).ToArray();
    }
}
