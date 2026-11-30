using System.Net;
using System.Text;
using CP.Infrastructure.ActiveCampaign;
using Microsoft.Extensions.Options;

namespace CP.Tests.Infrastructure;

/// <summary>Il client ActiveCampaign con risposte HTTP simulate: nessuna chiamata vera.</summary>
public sealed class ActiveCampaignTests
{
    private sealed class Risposte(Func<HttpRequestMessage, (HttpStatusCode, string)> rispondi) : HttpMessageHandler
    {
        public List<string> Chiamate { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage richiesta, CancellationToken ct)
        {
            var corpo = richiesta.Content is null ? "" : await richiesta.Content.ReadAsStringAsync(ct);
            Chiamate.Add($"{richiesta.Method} {richiesta.RequestUri!.PathAndQuery} {corpo}".Trim());
            Assert.Equal("chiave-segreta", richiesta.Headers.GetValues("Api-Token").Single());
            var (stato, json) = rispondi(richiesta);
            return new HttpResponseMessage(stato) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }

    private static ClienteActiveCampaign Cliente(Risposte r, string url = "https://consulensonline.api-us1.com") =>
        new(new HttpClient(r), Options.Create(new OpzioniActiveCampaign { Url = url, Chiave = "chiave-segreta" }));

    [Fact]
    public async Task Trova_il_tag_aggiorna_il_contatto_e_applica_il_tag()
    {
        var r = new Risposte(q => q.RequestUri!.AbsolutePath switch
        {
            "/api/3/tags" => (HttpStatusCode.OK, """{"tags":[{"id":"7","tag":"altro"},{"id":"9","tag":"leadCollaborazioni"}]}"""),
            "/api/3/contact/sync" => (HttpStatusCode.OK, """{"contact":{"id":"123"}}"""),
            "/api/3/contactTags" => (HttpStatusCode.OK, """{"contactTag":{"id":"1"}}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        var esito = await Cliente(r).InviaLeadAsync(new("Anna", "Bianchi", "anna@cliente.it", null));
        Assert.Equal(("123", "9"), (esito.IdContatto, esito.IdTag));
        Assert.Equal(3, r.Chiamate.Count);
        Assert.StartsWith("GET /api/3/tags?limit=100&offset=0", r.Chiamate[0]);
        Assert.DoesNotContain("phone", r.Chiamate[1]);
        Assert.Contains("\"contact\":\"123\",\"tag\":\"9\"", r.Chiamate[2]);
    }

    [Fact]
    public async Task Senza_il_tag_non_tocca_il_contatto()
    {
        var r = new Risposte(_ => (HttpStatusCode.OK, """{"tags":[{"id":"7","tag":"altro"}]}"""));
        var ex = await Assert.ThrowsAsync<ErroreActiveCampaign>(() => Cliente(r).InviaLeadAsync(new("A", "B", "a@b.it", null)));
        Assert.Contains("non trovato", ex.Message);
        Assert.Single(r.Chiamate);
    }

    [Theory]
    [InlineData("http://consulensonline.api-us1.com")]
    [InlineData("https://esempio.it")]
    [InlineData("https://consulensonline.api-us1.com:8443")]
    [InlineData("https://consulensonline.api-us1.com/altro")]
    public async Task La_chiave_non_parte_verso_indirizzi_che_non_sono_di_ActiveCampaign(string url)
    {
        var r = new Risposte(_ => (HttpStatusCode.OK, "{}"));
        await Assert.ThrowsAsync<ErroreActiveCampaign>(() => Cliente(r, url).InviaLeadAsync(new("A", "B", "a@b.it", null)));
        Assert.Empty(r.Chiamate);
    }

    [Fact]
    public async Task Il_tag_Revolut_si_crea_se_manca_e_non_si_aggiunge_due_volte()
    {
        var giaTaggato = false;
        var r = new Risposte(q => q.RequestUri!.AbsolutePath switch
        {
            "/api/3/tags" when q.Method == HttpMethod.Get => (HttpStatusCode.OK, """{"tags":[{"id":"4","tag":"Revolut Business"}]}"""),
            "/api/3/tags" => (HttpStatusCode.Created, """{"tag":{"id":"15","tag":"Revolut"}}"""),
            "/api/3/contact/sync" => (HttpStatusCode.OK, """{"contact":{"id":"123"}}"""),
            "/api/3/contacts/123/contactTags" => (HttpStatusCode.OK, giaTaggato ? """{"contactTags":[{"tag":"4"},{"tag":"15"}]}""" : """{"contactTags":[{"tag":"4"}]}"""),
            "/api/3/contactTags" => (HttpStatusCode.Created, """{"contactTag":{"id":"1"}}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        });
        await Cliente(r).AggiungiTagAsync("anna@cliente.it", "Revolut");
        Assert.Equal(5, r.Chiamate.Count);
        Assert.StartsWith("GET /api/3/tags?search=Revolut&limit=100", r.Chiamate[0]);
        Assert.Contains("\"tag\":\"Revolut\",\"tagType\":\"contact\"", r.Chiamate[1]);
        // Solo l'email: nome, telefono, liste e consensi del contatto restano com'erano.
        Assert.Equal("POST /api/3/contact/sync {\"contact\":{\"email\":\"anna@cliente.it\"}}", r.Chiamate[2]);
        Assert.Contains("\"contact\":\"123\",\"tag\":\"15\"", r.Chiamate[4]);

        // Il contatto ha già il tag: nessuna nuova assegnazione.
        giaTaggato = true;
        r.Chiamate.Clear();
        await Cliente(r).AggiungiTagAsync("anna@cliente.it", "Revolut");
        Assert.DoesNotContain(r.Chiamate, x => x.StartsWith("POST /api/3/contactTags", StringComparison.Ordinal));

        await Assert.ThrowsAsync<ErroreActiveCampaign>(() => Cliente(r).AggiungiTagAsync("non è un'email", "Revolut"));
    }

    [Fact]
    public async Task Un_errore_http_diventa_un_messaggio_leggibile()
    {
        var r = new Risposte(_ => (HttpStatusCode.Forbidden, "{}"));
        var ex = await Assert.ThrowsAsync<ErroreActiveCampaign>(() => Cliente(r).InviaLeadAsync(new("A", "B", "a@b.it", null)));
        Assert.Equal("ActiveCampaign HTTP 403.", ex.Message);
    }
}
