using System.Text.Json;
using System.Text.RegularExpressions;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Web.Infrastruttura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Campagne Revolut senza PHP nostro (fase 10): ogni codice è un coupon nativo di WooCommerce gestito dal portale.</summary>
public sealed partial class CampagneNativeWebTests : IDisposable
{
    private readonly AppFactory _app = new() { CampagneNative = true };

    public void Dispose() => _app.Dispose();

    private static JsonElement Json(string s) => JsonDocument.Parse(s).RootElement.Clone();

    private async Task<HttpClient> Admin()
    {
        var email = $"admin{Guid.NewGuid():N}@test.it";
        await _app.CreaAmministratore(email);
        var c = _app.CreateClient();
        await c.Accedi(email);
        return c;
    }

    private async Task<Guid> Campagna(HttpClient c)
    {
        var revolut = await _app.ConDb(async db =>
        {
            var x = new Collaboratore("Revolut Ltd", "partner@revolut.test", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, DateTime.UtcNow);
            db.Collaboratori.Add(x);
            await db.SaveChangesAsync();
            return x;
        });
        await c.InviaFormMultiplo("/Campagne/Nuova", "/Campagne/Nuova", [new("PartnerId", revolut.Id.ToString()), new("Nome", "Revolut Pro"),
            new("Forfettario", "43109"), new("Semplificato", "43110"), new("Ordinario", "43111"), new("Apertura", "43112"), new("Annuali", "6641, 34129")]);
        return await _app.ConDb(db => db.Campagne.Select(x => x.Id).SingleAsync());
    }

    private async Task<(Guid Lotto, List<string> Codici)> LottoSincronizzato(HttpClient c, Guid campagna, int quantita)
    {
        await c.InviaFormMultiplo($"/Campagne/Dettaglio/{campagna}", "/Campagne/NuovoLotto", [new("id", campagna.ToString()), new("piano", "Standard"), new("quantita", quantita.ToString())]);
        var lotto = await _app.ConDb(db => db.LottiCodici.Select(l => l.Id).SingleAsync());
        await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        var csv = await (await c.GetAsync($"/Campagne/ScaricaLotto?lottoId={lotto}")).Content.ReadAsStringAsync();
        return (lotto, CodiceDieci().Matches(csv).Select(m => m.Value).ToList());
    }

    private List<JsonElement> Lotti() =>
        _app.Woo.Scritture.Where(s => s.Percorso == "coupons/batch").Select(s => Json(s.Corpo)).ToList();

    [GeneratedRegex("REV-S[A-HJ-NP-Z2-9]{10}")]
    private static partial Regex CodiceDieci();

    [Fact]
    public async Task Il_lotto_diventa_coupon_nativi_monouso_con_codici_da_dieci_caratteri_e_ripeterlo_non_duplica()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (lotto, codici) = await LottoSincronizzato(c, campagna, 3);

        Assert.Equal(3, codici.Count);
        var primo = Assert.Single(Lotti());
        var creati = primo.GetProperty("create").EnumerateArray().ToList();
        Assert.Equal(3, creati.Count);
        foreach (var x in creati)
        {
            Assert.Matches("^REV-S[A-HJ-NP-Z2-9]{10}$", x.GetProperty("code").GetString()!);
            Assert.Equal(("percent", "100", 1, 1, true), (x.GetProperty("discount_type").GetString(), x.GetProperty("amount").GetString(),
                x.GetProperty("usage_limit").GetInt32(), x.GetProperty("usage_limit_per_user").GetInt32(), x.GetProperty("individual_use").GetBoolean()));
            Assert.Equal([43109, 43110, 43111], x.GetProperty("product_ids").EnumerateArray().Select(p => p.GetInt32()));
            Assert.Equal("", x.GetProperty("date_expires").GetString());
        }
        Assert.Equal(codici.Order(), creati.Select(x => x.GetProperty("code").GetString()!).Order());
        Assert.True(await _app.ConDb(db => db.CodiciCampagna.AllAsync(k => k.IdCouponWoo != null)));
        Assert.Equal(StatoSincronizzazioneLotto.Sincronizzato, await _app.ConDb(db => db.LottiCodici.Select(l => l.Sincronizzazione).SingleAsync()));

        // Ripetere la sincronizzazione aggiorna i coupon esistenti, senza crearne altri né rimandare il testo.
        await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        var secondo = Lotti()[1];
        Assert.Empty(secondo.GetProperty("create").EnumerateArray());
        Assert.Equal(3, secondo.GetProperty("update").GetArrayLength());
        Assert.All(secondo.GetProperty("update").EnumerateArray(), x => Assert.False(x.TryGetProperty("code", out _)));
    }

    [Fact]
    public async Task Al_cambio_i_codici_gia_usati_col_plugin_nascono_scaduti_e_quelli_senza_testo_si_segnalano()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var dettaglio = $"/Campagne/Dettaglio/{campagna}";
        await c.InviaFormMultiplo(dettaglio, "/Campagne/NuovoLotto", [new("id", campagna.ToString()), new("piano", "Standard"), new("quantita", "2")]);
        var lotto = await _app.ConDb(db => db.LottiCodici.Select(l => l.Id).SingleAsync());
        // Come un lotto del plugin: un codice ha già la prova confermata, ma nessun coupon nativo.
        var usato = await _app.ConDb(async db =>
        {
            var k = await db.CodiciCampagna.OrderBy(x => x.Id).FirstAsync();
            k.AggiornaUtilizzo(UtilizzoCodice.Vuoto with { OrdineProvaId = 9, ProvaPagata = true, InizioProva = "2026-06-01 10:00:00", StatoOrdineProva = "completed" }, DateTime.UtcNow);
            await db.SaveChangesAsync();
            return k.Id.ToString();
        });

        await c.InviaForm(dettaglio, "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        var creati = Assert.Single(Lotti()).GetProperty("create").EnumerateArray().ToList();
        string Scadenza(bool diUsato) => creati.Single(x => (x.GetProperty("meta_data")[0].GetProperty("value").GetString() == usato) == diUsato).GetProperty("date_expires").GetString()!;
        // Il coupon nasce con zero utilizzi: senza scadenza il codice usato varrebbe un'altra volta.
        Assert.Equal(DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), Scadenza(true));
        Assert.Equal("", Scadenza(false));

        // Un vecchio codice di cui il portale ha solo l'impronta: il lotto lo segnala e la sincronizzazione chiede il CSV.
        await _app.ConDb(async db =>
        {
            var adesso = DateTime.UtcNow;
            db.CodiciCampagna.Remove(await db.CodiciCampagna.FirstAsync(x => x.Id.ToString() != usato));
            db.CodiciCampagna.Add(CodiceCampagna.Importato(Guid.NewGuid(), lotto, CodiciCampagna.Impronta("REV-SABCDEF"), "REV-S…DEF", null, null, null, false, "",
                true, null, 0, UtilizzoCodice.Vuoto, adesso, adesso));
            return await db.SaveChangesAsync();
        });
        Assert.Contains("1 senza testo", await (await c.GetAsync(dettaglio)).Testo());
        var r = await c.InviaForm(dettaglio, "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        Assert.Contains("recupera prima il CSV", await r.Testo());
    }

    [Fact]
    public async Task Disattivare_un_lotto_fa_scadere_i_suoi_coupon_e_riattivarlo_li_riapre()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (lotto, _) = await LottoSincronizzato(c, campagna, 2);
        var dettaglio = $"/Campagne/Dettaglio/{campagna}";
        var ieri = DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'");

        await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Disattiva", ["ritorno"] = dettaglio });
        var disattiva = Lotti().Last().GetProperty("update").EnumerateArray().ToList();
        Assert.Equal(2, disattiva.Count);
        Assert.All(disattiva, x => Assert.Equal(ieri, x.GetProperty("date_expires").GetString()));
        Assert.False(await _app.ConDb(db => db.LottiCodici.Select(l => l.Attivo).SingleAsync()));
        Assert.Empty(await _app.ConDb(db => db.OperazioniCampagna.ToListAsync()));   // niente coda delle operazioni

        await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Attiva", ["ritorno"] = dettaglio });
        Assert.All(Lotti().Last().GetProperty("update").EnumerateArray(), x => Assert.Equal("", x.GetProperty("date_expires").GetString()));

        // WooCommerce non risponde: la modifica resta nel portale e il lotto va riallineato con "Sincronizza".
        _app.Woo.ErroriScrittura["coupons/batch"] = (System.Net.HttpStatusCode.ServiceUnavailable, "{}");
        var r = await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Disattiva", ["ritorno"] = dettaglio });
        Assert.Contains("Modifica salvata nel portale, ma WooCommerce non l'ha ricevuta", await r.Testo());
        Assert.Equal((false, StatoSincronizzazioneLotto.Errore), await _app.ConDb(db => db.LottiCodici.Select(l => ValueTuple.Create(l.Attivo, l.Sincronizzazione)).SingleAsync()));
    }

    [Fact]
    public async Task Prove_e_conversioni_si_leggono_dagli_ordini_e_un_codice_usato_non_si_revoca()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (lotto, codici) = await LottoSincronizzato(c, campagna, 3);
        _app.Woo.Ordini.Add(Json($$"""
            {"id":501,"status":"completed","customer_id":77,"total":"0.00","date_created_gmt":"2026-11-02T08:59:00","date_completed_gmt":"2026-11-02T09:00:00",
             "billing":{"first_name":"Giulia","last_name":"Neri","email":"giulia@test.it"},"coupon_lines":[{"code":"{{codici[0].ToLowerInvariant()}}"}],
             "line_items":[{"product_id":43109,"variation_id":0}],"meta_data":[]}
            """));
        _app.Woo.Ordini.Add(Json("""
            {"id":502,"status":"processing","customer_id":77,"total":"300.00","date_created_gmt":"2027-05-03T10:00:00",
             "billing":{"first_name":"Giulia","last_name":"Neri","email":"giulia@test.it"},"coupon_lines":[],"line_items":[{"product_id":6641,"variation_id":0}]}
            """));
        _app.Woo.Ordini.Add(Json($$"""
            {"id":503,"status":"failed","customer_id":0,"total":"0.00","date_created_gmt":"2026-11-05T08:00:00",
             "billing":{"first_name":"Luca","last_name":"Bianchi","email":"luca@test.it"},"coupon_lines":[{"code":"{{codici[1]}}"}],"line_items":[{"product_id":43110,"variation_id":0}]}
            """));
        var dettaglio = $"/Campagne/Dettaglio/{campagna}";
        await c.InviaForm(dettaglio, "/Campagne/AggiornaUtilizzi", new() { ["lottoId"] = lotto.ToString() });

        var perCodice = await _app.ConDb(async db => (await db.CodiciCampagna.ToListAsync()).ToDictionary(k => k.Etichetta));
        var giulia = perCodice[CodiciCampagna.Etichetta(codici[0])].Utilizzo;
        Assert.Equal((501L, "forfettario", true, "2026-11-02 09:00:00", "2027-05-02 09:00:00"), (giulia.OrdineProvaId, giulia.Regime, giulia.ProvaPagata, giulia.InizioProva, giulia.FineProva));
        Assert.Equal((502L, true, "giulia@test.it", "Giulia Neri"), (giulia.OrdinePianoId, giulia.PianoPagato, giulia.ClienteEmail, giulia.ClienteNome));
        Assert.Equal("Convertito", giulia.Stato(DateTime.UtcNow));
        var luca = perCodice[CodiciCampagna.Etichetta(codici[1])].Utilizzo;
        Assert.Equal((503L, false, (string?)null, "semplificato"), (luca.OrdineProvaId, luca.ProvaPagata, luca.InizioProva, luca.Regime));
        Assert.Equal(0L, perCodice[CodiciCampagna.Etichetta(codici[2])].Utilizzo.OrdineProvaId);

        // Un codice usato non si revoca; uno libero sì, e il suo coupon scade.
        var usato = perCodice[CodiciCampagna.Etichetta(codici[0])].Id;
        var libero = perCodice[CodiciCampagna.Etichetta(codici[2])].Id;
        var ritorno = $"/Campagne/Codici/{campagna}";
        var r = await c.InviaForm(ritorno, "/Campagne/Revoca", new() { ["codiceId"] = usato.ToString(), ["ritorno"] = ritorno });
        Assert.Contains("già stato usato", await r.Testo());
        await c.InviaForm(ritorno, "/Campagne/Revoca", new() { ["codiceId"] = libero.ToString(), ["ritorno"] = ritorno });
        var revoca = Assert.Single(Lotti().Last().GetProperty("update").EnumerateArray());
        Assert.Equal(DateTime.UtcNow.Date.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"), revoca.GetProperty("date_expires").GetString());
        Assert.True(await _app.ConDb(db => db.CodiciCampagna.Where(k => k.Id == libero).Select(k => k.Utilizzo.Revocato).SingleAsync()));
    }

    private async Task<string> Webhook(string ordine, string argomento, string consegna)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/woocommerce") { Content = new StringContent(ordine, System.Text.Encoding.UTF8, "application/json") };
        r.Headers.Add("X-WC-Webhook-Signature", Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(AppFactory.SegretoWoo), System.Text.Encoding.UTF8.GetBytes(ordine))));
        r.Headers.Add("X-WC-Webhook-Topic", argomento);
        r.Headers.Add("X-WC-Webhook-Delivery-ID", consegna);
        var risposta = await _app.CreateClient().SendAsync(r);
        Assert.Equal(System.Net.HttpStatusCode.OK, risposta.StatusCode);
        await _app.ConDb(async db =>
        {
            var elaborazione = _app.Services.GetRequiredService<ElaborazioneWebhook>();
            foreach (var id in await db.EventiWebhook.Where(e => e.Stato == CP.Domain.Integrazioni.StatoEvento.Ricevuto).Select(e => e.Id).ToListAsync())
                await elaborazione.ElaboraAsync(id, CancellationToken.None);
            return 0;
        });
        return await risposta.Content.ReadAsStringAsync();
    }

    private Task<Dictionary<string, CodiceCampagna>> CodiciDb() =>
        _app.ConDb(async db => (await db.CodiciCampagna.AsNoTracking().ToListAsync()).ToDictionary(k => k.Etichetta));

    [Fact]
    public async Task Gli_ordini_dal_webhook_avviano_la_prova_danno_il_tag_Revolut_e_segnano_la_conversione()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (_, codici) = await LottoSincronizzato(c, campagna, 3);
        var anna = CodiciCampagna.Etichetta(codici[0]);

        // La prova con il codice (WooCommerce lo scrive in minuscolo): l'ordine si salva, la prova parte e il cliente riceve il tag.
        var prova = $$"""
            {"id":601,"status":"processing","customer_id":88,"total":"0.00","date_created_gmt":"2026-11-30T10:00:00","date_paid_gmt":"2026-11-30T10:00:05",
             "billing":{"first_name":"Anna","last_name":"Verdi","email":"anna@test.it"},"coupon_lines":[{"code":"{{codici[0].ToLowerInvariant()}}"}],
             "line_items":[{"product_id":43109,"variation_id":0}],"meta_data":[]}
            """;
        _app.Woo.Ordini.Add(Json(prova));
        Assert.DoesNotContain("ignored", await Webhook(prova, "order.created", "d-1"));
        var u = (await CodiciDb())[anna];
        Assert.Equal((601L, 88L, true, "2026-11-30 10:00:05", "2027-05-30 10:00:05"), (u.Utilizzo.OrdineProvaId, u.Utilizzo.ClienteId, u.Utilizzo.ProvaPagata, u.Utilizzo.InizioProva, u.Utilizzo.FineProva));
        Assert.Equal(StatoTagCliente.Assegnato, u.TagCliente);
        Assert.Equal([("anna@test.it", "Revolut")], _app.ActiveCampaign.Tag);

        // Lo stesso ordine aggiornato non rimanda il tag.
        await Webhook(prova, "order.updated", "d-2");
        Assert.Single(_app.ActiveCampaign.Tag);

        // Dopo la prova Anna compra un piano della campagna: l'ordine si salva ed è la conversione.
        var piano = """
            {"id":602,"status":"processing","customer_id":88,"total":"300.00","date_created_gmt":"2027-05-01T09:00:00",
             "billing":{"first_name":"Anna","last_name":"Verdi","email":"anna@test.it"},"coupon_lines":[],"line_items":[{"product_id":6641,"variation_id":0}],"meta_data":[]}
            """;
        _app.Woo.Ordini.Add(Json(piano));
        Assert.DoesNotContain("ignored", await Webhook(piano, "order.created", "d-3"));
        Assert.Equal((602L, true, "Convertito"), ((await CodiciDb())[anna].Utilizzo.OrdinePianoId, (await CodiciDb())[anna].Utilizzo.PianoPagato,
            (await CodiciDb())[anna].Utilizzo.Stato(DateTime.UtcNow)));

        // Un altro acquisto di Anna fuori dalla campagna, e il piano di un cliente senza codice, non si salvano.
        Assert.Contains("ignored", await Webhook("""{"id":603,"status":"processing","customer_id":88,"billing":{"email":"anna@test.it"},"coupon_lines":[],"line_items":[{"product_id":10}]}""", "order.created", "d-4"));
        Assert.Contains("ignored", await Webhook("""{"id":604,"status":"processing","customer_id":99,"billing":{"email":"altro@test.it"},"coupon_lines":[],"line_items":[{"product_id":6641}]}""", "order.created", "d-5"));
        Assert.Equal(3, await _app.ConDb(db => db.EventiWebhook.CountAsync()));
    }

    [Fact]
    public async Task Se_ActiveCampaign_non_risponde_il_tag_resta_in_attesa_e_si_riprova_piu_tardi()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (_, codici) = await LottoSincronizzato(c, campagna, 1);
        _app.ActiveCampaign.Errore = "ActiveCampaign HTTP 503.";
        var prova = $$"""
            {"id":701,"status":"completed","customer_id":0,"total":"0.00","date_created_gmt":"2026-11-30T10:00:00","date_completed_gmt":"2026-11-30T10:01:00",
             "billing":{"first_name":"Ospite","last_name":"Senza account","email":"ospite@test.it"},"coupon_lines":[{"code":"{{codici[0]}}"}],
             "line_items":[{"product_id":43110,"variation_id":0}],"meta_data":[]}
            """;
        _app.Woo.Ordini.Add(Json(prova));
        await Webhook(prova, "order.created", "d-1");

        var k = Assert.Single((await CodiciDb()).Values);
        Assert.Equal(("semplificato", StatoTagCliente.DaAssegnare, 1, "ActiveCampaign HTTP 503."), (k.Utilizzo.Regime, k.TagCliente, k.TentativiTag, k.ErroreTag));
        Assert.InRange(k.ProssimoTentativoTag!.Value, DateTime.UtcNow.AddSeconds(100), DateTime.UtcNow.AddSeconds(130));
        Assert.Contains("Tag Revolut in attesa (1 tentativi)", await (await c.GetAsync($"/Campagne/Codici/{campagna}")).Testo());

        // Il prossimo tentativo non è ancora dovuto: anche con ActiveCampaign di nuovo in piedi non parte nulla.
        _app.ActiveCampaign.Errore = null;
        using (var scope = _app.Services.CreateScope()) await scope.ServiceProvider.GetRequiredService<TagClientiRevolut>().AssegnaAsync();
        Assert.Empty(_app.ActiveCampaign.Tag);
    }

    private async Task<(System.Net.HttpStatusCode Stato, JsonElement Corpo, HttpResponseMessage Risposta)> Questionario(object risposte, string origine = AppFactory.OrigineLanding)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/questionario-revolut") { Content = JsonContent(risposte) };
        r.Headers.Add("Origin", origine);
        var risposta = await _app.CreateClient().SendAsync(r);
        var testo = await risposta.Content.ReadAsStringAsync();
        return (risposta.StatusCode, testo.StartsWith('{') ? Json(testo) : Json("{}"), risposta);
    }

    private static StringContent JsonContent(object o) => new(JsonSerializer.Serialize(o), System.Text.Encoding.UTF8, "application/json");

    [Fact]
    public async Task Il_questionario_della_landing_indica_la_prova_e_ricorda_la_risposta_per_l_ordine()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var (lotto, codici) = await LottoSincronizzato(c, campagna, 2);
        Assert.Contains("questionario-revolut.js", await (await c.GetAsync("/Campagne")).Testo());

        // Chi vuole aprire la Partita IVA da professionista: forfettario, 6 mesi, prova 43109. Il codice si scrive come capita.
        var (stato, e, risposta) = await Questionario(new { code = $" {codici[0].ToLowerInvariant()} ", need = "opening", selection = "professional" });
        Assert.Equal(System.Net.HttpStatusCode.OK, stato);
        Assert.Equal((false, 43109, 6, "Regime Forfettario", true, codici[0]), (e.GetProperty("assistance").GetBoolean(), e.GetProperty("productId").GetInt32(),
            e.GetProperty("months").GetInt32(), e.GetProperty("regimeTitle").GetString(), e.GetProperty("opening").GetBoolean(), e.GetProperty("code").GetString()));
        Assert.Equal(AppFactory.OrigineLanding, risposta.Headers.GetValues("Access-Control-Allow-Origin").Single());
        var k = (await CodiciDb())[CodiciCampagna.Etichetta(codici[0])];
        Assert.Equal(("Apertura Partita IVA", "forfettario"), (k.RichiestaQuestionario, k.RegimeQuestionario));

        // Chi ha già la Partita IVA in ordinario: 3 mesi, prova 43111. Chi non sa: assistenza, il codice resta libero.
        (_, e, _) = await Questionario(new { code = codici[1], need = "switch", selection = "ordinario" });
        Assert.Equal((43111, 3, false), (e.GetProperty("productId").GetInt32(), e.GetProperty("months").GetInt32(), e.GetProperty("opening").GetBoolean()));
        (_, e, _) = await Questionario(new { code = codici[1], need = "switch", selection = "unknown" });
        Assert.True(e.GetProperty("assistance").GetBoolean());
        Assert.Contains("non è stato utilizzato", e.GetProperty("message").GetString());

        // Risposte incomplete; codici inesistenti, già usati o di un lotto disattivato: sempre lo stesso messaggio.
        (stato, e, _) = await Questionario(new { code = codici[1], need = "opening", selection = "ordinario" });
        Assert.Equal((System.Net.HttpStatusCode.BadRequest, "Completa le risposte prima di continuare."), (stato, e.GetProperty("message").GetString()));
        (stato, e, _) = await Questionario(new { code = "REV-SABCDEFGHJK", need = "switch", selection = "ordinario" });
        var nonDisponibile = e.GetProperty("message").GetString();
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, stato);
        Assert.StartsWith("Codice Revolut non disponibile", nonDisponibile);

        // Una pagina di un altro sito non riceve il permesso CORS: il browser non le farà leggere la risposta.
        (_, _, risposta) = await Questionario(new { code = codici[1], need = "switch", selection = "ordinario" }, "https://altro.test");
        Assert.False(risposta.Headers.Contains("Access-Control-Allow-Origin"));

        // L'ordine di prova arriva: la richiesta del questionario finisce sul codice e, come nota, sull'ordine.
        var prova = $$"""
            {"id":801,"status":"completed","customer_id":5,"total":"0.00","date_created_gmt":"2026-11-30T10:00:00","date_completed_gmt":"2026-11-30T10:01:00",
             "billing":{"first_name":"Pia","last_name":"Rossi","email":"pia@test.it"},"coupon_lines":[{"code":"{{codici[0].ToLowerInvariant()}}"}],
             "line_items":[{"product_id":43109,"variation_id":0}],"meta_data":[]}
            """;
        _app.Woo.Ordini.Add(Json(prova));
        await Webhook(prova, "order.created", "d-1");
        k = (await CodiciDb())[CodiciCampagna.Etichetta(codici[0])];
        Assert.Equal(("Apertura Partita IVA", true), (k.Utilizzo.TipoRichiesta, k.Utilizzo.AperturaInclusa));
        var nota = Assert.Single(_app.Woo.Scritture, s => s.Percorso == "orders/801/notes");
        Assert.Contains("Richiesta Revolut: Apertura Partita IVA, regime forfettario", nota.Corpo);
        await Webhook(prova, "order.updated", "d-2");
        Assert.Single(_app.Woo.Scritture, s => s.Percorso == "orders/801/notes");

        (_, e, _) = await Questionario(new { code = codici[0], need = "switch", selection = "forfettario" });
        Assert.Equal(nonDisponibile, e.GetProperty("message").GetString());
        var dettaglio = $"/Campagne/Dettaglio/{campagna}";
        await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Disattiva", ["ritorno"] = dettaglio });
        (_, e, _) = await Questionario(new { code = codici[1], need = "switch", selection = "forfettario" });
        Assert.Equal(nonDisponibile, e.GetProperty("message").GetString());
    }

    [Fact]
    public async Task Il_questionario_accetta_poche_richieste_per_indirizzo()
    {
        for (var i = 0; i < 30; i++) Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await Questionario(new { code = "x", need = "switch", selection = "ordinario" })).Stato);
        var (stato, _, risposta) = await Questionario(new { code = "x", need = "switch", selection = "ordinario" });
        Assert.Equal(System.Net.HttpStatusCode.TooManyRequests, stato);
        // Anche il rifiuto porta il permesso CORS, così la landing può mostrare il messaggio.
        Assert.True(risposta.Headers.Contains("Access-Control-Allow-Origin"));
    }
}
