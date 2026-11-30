using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.ActiveCampaign;

/// <summary>
/// Connessione ad ActiveCampaign (sezione "ActiveCampaign"): URL dell'account (https://nome.api-usN.com) e chiave API,
/// negli user-secrets o nelle variabili d'ambiente.
/// </summary>
public sealed partial class OpzioniActiveCampaign
{
    public string? Url { get; set; }
    public string? Chiave { get; set; }

    public bool Configurato => !string.IsNullOrWhiteSpace(Chiave) && !string.IsNullOrWhiteSpace(Url);

    /// <summary>
    /// Indirizzo delle API, solo se l'URL è quello di un account ActiveCampaign (https, host *.api-usN.com, senza credenziali,
    /// porta, query o frammento): la chiave non deve mai partire verso un altro sito.
    /// </summary>
    public string IndirizzoApi()
    {
        if (!Uri.TryCreate(Url, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || !HostValido().IsMatch(u.Host)
            || u.UserInfo.Length > 0 || !u.IsDefaultPort || u.Query.Length > 0 || u.Fragment.Length > 0
            || u.AbsolutePath is not ("/" or "/api/3" or "/api/3/"))
            throw new ErroreActiveCampaign("Configurazione URL ActiveCampaign non valida.");
        return $"https://{u.Host}/api/3";
    }

    [GeneratedRegex(@"^[a-z0-9-]+\.api-us\d+\.com$")]
    private static partial Regex HostValido();
}

public sealed record ContattoActiveCampaign(string Nome, string Cognome, string Email, string? Telefono);

public sealed record EsitoActiveCampaign(string IdContatto, string IdTag);

public sealed class ErroreActiveCampaign(string messaggio) : Exception(messaggio);

public interface IActiveCampaign
{
    bool Configurato { get; }

    /// <summary>
    /// Crea o aggiorna il contatto e gli applica il tag <see cref="ClienteActiveCampaign.TagCollaborazioni"/>, che deve già
    /// esistere (non se ne crea uno scritto male). Lancia <see cref="ErroreActiveCampaign"/> con un messaggio da mostrare.
    /// </summary>
    Task<EsitoActiveCampaign> InviaLeadAsync(ContattoActiveCampaign contatto, CancellationToken ct = default);

    /// <summary>
    /// Aggiunge il tag al contatto con questa email, come <c>cpc_add_ac_revolut_tag</c> del plugin campagne: il tag si crea se
    /// manca, il contatto si crea o si ritrova dalla sola email (nomi, liste e consensi restano com'erano) e, se ha già il
    /// tag, non cambia nulla. Lancia <see cref="ErroreActiveCampaign"/>.
    /// </summary>
    Task AggiungiTagAsync(string email, string tag, CancellationToken ct = default);
}

/// <summary>Le stesse chiamate di <c>lib/integrations/activecampaign.ts</c> del vecchio portale.</summary>
internal sealed partial class ClienteActiveCampaign(HttpClient http, IOptions<OpzioniActiveCampaign> opzioni) : IActiveCampaign
{
    public const string TagCollaborazioni = "leadCollaborazioni";

    public bool Configurato => opzioni.Value.Configurato;

    public async Task<EsitoActiveCampaign> InviaLeadAsync(ContattoActiveCampaign contatto, CancellationToken ct = default)
    {
        if (!Configurato) throw new ErroreActiveCampaign("Configura URL e chiave di ActiveCampaign.");
        var api = opzioni.Value.IndirizzoApi();

        // Prima il tag, poi il contatto: se il tag non c'è, il contatto non viene toccato.
        string? idTag = null;
        for (var offset = 0; offset < 2000 && idTag is null; offset += 100)
        {
            var pagina = await ChiamaAsync(api, $"tags?limit=100&offset={offset}", null, ct);
            if (!pagina.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array)
                throw new ErroreActiveCampaign("Elenco tag ActiveCampaign non valido.");
            foreach (var t in tags.EnumerateArray())
                if (t.TryGetProperty("tag", out var nome) && nome.GetString() == TagCollaborazioni) { idTag = Testo(t, "id"); break; }
            if (tags.GetArrayLength() < 100) break;
        }
        if (idTag is null || !IdValido().IsMatch(idTag)) throw new ErroreActiveCampaign($"Tag {TagCollaborazioni} non trovato in ActiveCampaign.");

        var contattoJson = new Dictionary<string, string> { ["firstName"] = contatto.Nome, ["lastName"] = contatto.Cognome, ["email"] = contatto.Email };
        if (!string.IsNullOrWhiteSpace(contatto.Telefono)) contattoJson["phone"] = contatto.Telefono;
        var sincronizzato = await ChiamaAsync(api, "contact/sync", new { contact = contattoJson }, ct);
        var idContatto = sincronizzato.TryGetProperty("contact", out var c) ? Testo(c, "id") : null;
        if (idContatto is null || !IdValido().IsMatch(idContatto)) throw new ErroreActiveCampaign("ID contatto ActiveCampaign non valido.");

        await ChiamaAsync(api, "contactTags", new { contactTag = new { contact = idContatto, tag = idTag } }, ct);
        return new EsitoActiveCampaign(idContatto, idTag);
    }

    public async Task AggiungiTagAsync(string email, string tag, CancellationToken ct = default)
    {
        if (!Configurato) throw new ErroreActiveCampaign("Configura URL e chiave di ActiveCampaign.");
        if (!System.Net.Mail.MailAddress.TryCreate(email, out var indirizzo) || indirizzo.Address != email.Trim())
            throw new ErroreActiveCampaign("Email cliente non valida.");
        var api = opzioni.Value.IndirizzoApi();

        var trovati = await ChiamaAsync(api, $"tags?search={Uri.EscapeDataString(tag)}&limit=100", null, ct);
        if (!trovati.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Array) throw new ErroreActiveCampaign("Elenco tag ActiveCampaign non valido.");
        var idTag = tags.EnumerateArray().Where(t => string.Equals(Testo(t, "tag"), tag, StringComparison.OrdinalIgnoreCase)).Select(t => Testo(t, "id")).FirstOrDefault();
        if (idTag is null)
        {
            var creato = await ChiamaAsync(api, "tags", new { tag = new { tag, tagType = "contact", description = "" } }, ct);
            idTag = creato.TryGetProperty("tag", out var t) ? Testo(t, "id") : null;
        }
        if (idTag is null || !IdValido().IsMatch(idTag)) throw new ErroreActiveCampaign("ID tag ActiveCampaign non valido.");

        var sincronizzato = await ChiamaAsync(api, "contact/sync", new { contact = new { email = indirizzo.Address } }, ct);
        var idContatto = sincronizzato.TryGetProperty("contact", out var c) ? Testo(c, "id") : null;
        if (idContatto is null || !IdValido().IsMatch(idContatto)) throw new ErroreActiveCampaign("ID contatto ActiveCampaign non valido.");

        for (var offset = 0; offset < 10000; offset += 100)
        {
            var pagina = await ChiamaAsync(api, $"contacts/{idContatto}/contactTags?limit=100&offset={offset}", null, ct);
            if (!pagina.TryGetProperty("contactTags", out var legami) || legami.ValueKind != JsonValueKind.Array)
                throw new ErroreActiveCampaign("Tag contatto ActiveCampaign non validi.");
            if (legami.EnumerateArray().Any(l => Testo(l, "tag") == idTag)) return;
            if (legami.GetArrayLength() < 100)
            {
                await ChiamaAsync(api, "contactTags", new { contactTag = new { contact = idContatto, tag = idTag } }, ct);
                return;
            }
        }
        throw new ErroreActiveCampaign("Troppi tag sul contatto: verifica ActiveCampaign.");
    }

    private async Task<JsonElement> ChiamaAsync(string api, string percorso, object? corpo, CancellationToken ct)
    {
        using var richiesta = new HttpRequestMessage(corpo is null ? HttpMethod.Get : HttpMethod.Post, $"{api}/{percorso}");
        richiesta.Headers.Add("Api-Token", opzioni.Value.Chiave);
        if (corpo is not null) richiesta.Content = JsonContent.Create(corpo);
        HttpResponseMessage risposta;
        try { risposta = await http.SendAsync(richiesta, ct); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new ErroreActiveCampaign("ActiveCampaign non raggiungibile o tempo scaduto.");
        }
        using (risposta)
        {
            if (!risposta.IsSuccessStatusCode) throw new ErroreActiveCampaign($"ActiveCampaign HTTP {(int)risposta.StatusCode}.");
            try { return await risposta.Content.ReadFromJsonAsync<JsonElement>(ct); }
            catch (JsonException) { throw new ErroreActiveCampaign("Risposta ActiveCampaign non valida."); }
        }
    }

    private static string? Testo(JsonElement e, string proprieta) =>
        e.TryGetProperty(proprieta, out var v) ? v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString() : null;

    [GeneratedRegex(@"^[1-9]\d*$")]
    private static partial Regex IdValido();
}
