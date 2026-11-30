using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CP.Domain.Accessi;
using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Domain.Lead;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Analisi;
using CP.Web.Infrastruttura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Coupon pubblicati su WooCommerce e Stripe, sincronizzazione, webhook, coupon dei lead e analisi dei PDF.</summary>
public sealed class IntegrazioniWebTests : IDisposable
{
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private async Task<HttpClient> Admin()
    {
        var email = $"admin{Guid.NewGuid():N}@test.it";
        await _app.CreaAmministratore(email);
        var c = _app.CreateClient();
        await c.Accedi(email);
        return c;
    }

    private Task<Collaboratore> Collaboratore(string nome = "Mario Rossi", bool attivo = true) => _app.ConDb(async db =>
    {
        var c = new Collaboratore(nome, $"{nome.Replace(" ", ".").ToLowerInvariant()}@test.it", TipoCollaboratore.Partner,
            Enum.GetValues<SezionePortale>(), null, DateTime.UtcNow);
        if (!attivo) c.Sospendi(DateTime.UtcNow);
        db.Collaboratori.Add(c);
        await db.SaveChangesAsync();
        return c;
    });

    private static List<KeyValuePair<string, string>> Form(Guid proprietario, string codice = "ROSSI10", params Piattaforma[] piattaforme)
    {
        var campi = new List<KeyValuePair<string, string>>
        {
            new("Codice", codice), new("ProprietarioId", proprietario.ToString()), new("Tipo", "Cliente"), new("TipoSconto", "Percentuale"),
            new("Modo", "Unico"), new("Sconto", "10"), new("Durata", "SoloPrimoAnno"), new("Beneficiari", "TuttiGliAssociati"), new("Valuta", "EUR"),
        };
        foreach (var p in piattaforme.Length > 0 ? piattaforme : [Piattaforma.WooCommerce]) campi.Add(new("Piattaforme", p.ToString()));
        return campi;
    }

    private Task<Coupon> CouponDb(string codice) => _app.ConDb(db => db.Coupon.AsNoTracking().SingleAsync(c => c.Codice == codice));

    [Fact]
    public async Task Un_coupon_creato_nel_portale_va_su_WooCommerce_con_la_policy()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        var r = await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "rossi10"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("Coupon ROSSI10 creato (WooCommerce: aggiornato)", await r.Testo());

        var coupon = await CouponDb("ROSSI10");
        var link = Assert.Single(coupon.Collegamenti);
        Assert.Equal(StatoCollegamento.Sincronizzato, link.Stato);
        Assert.Equal("501", link.IdEsterno);
        var (metodo, percorso, corpo) = Assert.Single(_app.Woo.Scritture);
        Assert.Equal(("POST", "coupons"), (metodo, percorso));
        Assert.Contains("\"code\":\"ROSSI10\"", corpo);
        Assert.Contains("_consulens_coupon_policy", corpo);
        Assert.Empty(_app.Stripe.Create);
        Assert.Contains(await _app.ConDb(db => db.Registro.Select(v => v.Azione).ToListAsync()), a => a == "coupon.creato");

        // Il codice esiste già: niente doppioni.
        r = await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "ROSSI10"));
        Assert.Contains("esiste già", await r.Testo());
    }

    [Fact]
    public async Task Se_una_piattaforma_non_risponde_il_coupon_resta_salvato_con_l_errore()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        _app.Woo.Errore = "WooCommerce 500: errore interno";
        var r = await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id));
        Assert.Contains("ma non su tutte le piattaforme", await r.Testo());

        var link = Assert.Single((await CouponDb("ROSSI10")).Collegamenti);
        Assert.Equal(StatoCollegamento.Errore, link.Stato);
        Assert.Contains("errore interno", link.Errore);

        // Al salvataggio successivo riprova e crea il coupon.
        _app.Woo.Errore = null;
        var id = (await CouponDb("ROSSI10")).Id;
        await c.InviaFormMultiplo($"/Coupon/Modifica/{id}", $"/Coupon/Modifica/{id}", Form(mario.Id));
        Assert.Equal(StatoCollegamento.Sincronizzato, Assert.Single((await CouponDb("ROSSI10")).Collegamenti).Stato);
    }

    [Fact]
    public async Task Togliere_una_piattaforma_disattiva_il_coupon_su_quella_piattaforma()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id));
        var id = (await CouponDb("ROSSI10")).Id;
        // Senza scadenza si manda il testo vuoto: con null WooCommerce terrebbe la scadenza di prima (un coupon disattivato resterebbe scaduto).
        Assert.Contains("\"date_expires\":\"\"", _app.Woo.Scritture.Last(s => s.Percorso == "coupons").Corpo);

        await c.InviaFormMultiplo($"/Coupon/Modifica/{id}", $"/Coupon/Modifica/{id}", Form(mario.Id, "ROSSI10", Piattaforma.Stripe));
        var coupon = await CouponDb("ROSSI10");
        Assert.Equal(Piattaforma.Stripe, Assert.Single(coupon.Collegamenti).Piattaforma);
        var disattivazione = _app.Woo.Scritture.Last();
        Assert.Equal(("PUT", "coupons/501"), (disattivazione.Metodo, disattivazione.Percorso));
        Assert.Contains("date_expires", disattivazione.Corpo);
        var promozione = Assert.Single(_app.Stripe.Create);
        Assert.False(promozione.Ripetuta);
        Assert.Equal("ROSSI10", promozione.Codice);

        // Un nuovo salvataggio sostituisce il codice promozionale (Stripe non permette di cambiarne lo sconto).
        await c.InviaFormMultiplo($"/Coupon/Modifica/{id}", $"/Coupon/Modifica/{id}", Form(mario.Id, "ROSSI10", Piattaforma.Stripe));
        Assert.Equal("promo_1", Assert.Single(_app.Stripe.Sostituiti));
    }

    [Fact]
    public async Task Un_coupon_con_storico_non_si_elimina_ma_si_disattiva()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "SEGNALAZIONE10", Piattaforma.WooCommerce, Piattaforma.Stripe));
        var coupon = await CouponDb("SEGNALAZIONE10");
        Assert.Equal(TipoCoupon.Segnalazione, coupon.Tipo); // dal codice, anche se il form diceva Cliente
        await _app.ConDb(async db =>
        {
            db.Segnalazioni.Add(new Segnalazione(mario.Id, coupon.Id, new("Luca", "Verdi", "luca@test.it", null, null, null, "Tenuta contabile", null), DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });

        var r = await c.InviaForm($"/Coupon/Modifica/{coupon.Id}", $"/Coupon/Elimina/{coupon.Id}", []);
        Assert.Contains("non può essere eliminato", await r.Testo());
        Assert.Empty(_app.Woo.Eliminati);

        r = await c.InviaForm($"/Coupon/Modifica/{coupon.Id}", $"/Coupon/Disattiva/{coupon.Id}", []);
        Assert.Contains("disattivato", await r.Testo());
        Assert.False((await CouponDb("SEGNALAZIONE10")).Attivo);
        Assert.Equal("promo_1", Assert.Single(_app.Stripe.Disattivati));
    }

    [Fact]
    public async Task Prima_del_cambio_si_riscrivono_su_WooCommerce_tutti_i_coupon_partner()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "ROSSI10"));
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "ROSSI20"));
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "SOLOSTRIPE", Piattaforma.Stripe));
        var spento = (await CouponDb("ROSSI20")).Id;
        await c.InviaForm($"/Coupon/Modifica/{spento}", $"/Coupon/Disattiva/{spento}", []);
        var prima = _app.Woo.Scritture.Count;

        var r = await c.InviaForm("/Coupon", "/Coupon/Ripubblica", []);
        Assert.Contains("Coupon riscritti su WooCommerce: 1 attivi e 1 disattivati.", await r.Testo());
        var scritte = _app.Woo.Scritture.Skip(prima).ToList();
        Assert.Equal(2, scritte.Count);
        // Quello attivo con i campi nativi e la policy, senza scadenza; quello disattivato resta scaduto. Solo Stripe: non si tocca.
        var attivo = JsonDocument.Parse(scritte.Single(s => s.Corpo.Contains("_consulens_coupon_policy")).Corpo).RootElement;
        Assert.Equal(("percent", "10.00", ""), (attivo.GetProperty("discount_type").GetString(), attivo.GetProperty("amount").GetString(), attivo.GetProperty("date_expires").GetString()));
        var scaduto = JsonDocument.Parse(scritte.Single(s => !s.Corpo.Contains("_consulens_coupon_policy")).Corpo).RootElement;
        Assert.Equal(DateTime.UtcNow.AddDays(-1).Date, DateTime.Parse(scaduto.GetProperty("date_expires").GetString()!, null, System.Globalization.DateTimeStyles.AdjustToUniversal).Date);
        Assert.All(scritte, s => Assert.Equal("PUT", s.Metodo));
    }

    [Fact]
    public async Task Un_coupon_senza_storico_si_elimina_anche_dalle_piattaforme()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "ROSSI10", Piattaforma.WooCommerce, Piattaforma.Stripe));
        var id = (await CouponDb("ROSSI10")).Id;

        var r = await c.InviaForm($"/Coupon/Modifica/{id}", $"/Coupon/Elimina/{id}", []);
        Assert.Contains("Coupon ROSSI10 eliminato", await r.Testo());
        Assert.Equal("coupons/501", Assert.Single(_app.Woo.Eliminati));
        Assert.Equal("promo_1", Assert.Single(_app.Stripe.Disattivati));
        Assert.False(await _app.ConDb(db => db.Coupon.AnyAsync()));
    }

    [Fact]
    public async Task I_beneficiari_devono_essere_attivi()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        var sospeso = await Collaboratore("Anna Bianchi", attivo: false);
        var campi = Form(mario.Id);
        campi.Add(new("Associati", sospeso.Id.ToString()));
        var r = await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", campi);
        Assert.Contains("devono essere attivi", await r.Testo());
        Assert.Empty(_app.Woo.Scritture);
    }

    [Fact]
    public async Task Senza_il_permesso_coupon_lo_staff_non_vede_i_coupon()
    {
        var email = $"staff{Guid.NewGuid():N}@test.it";
        await _app.CreaStaff(email, PermessoStaff.Lead);
        var c = _app.CreateClient();
        await c.Accedi(email);
        foreach (var pagina in new[] { "/Coupon", "/Coupon/Nuovo", "/Integrazioni" })
            Assert.Contains("/Account/AccessoNegato", (await c.GetAsync(pagina)).RequestMessage!.RequestUri!.PathAndQuery);
    }

    private static JsonElement CouponWoo(int id, string codice, string importo, int proprietarioWp) => JsonDocument.Parse($$"""
        {"id":{{id}},"code":"{{codice}}","discount_type":"percent","amount":"{{importo}}","usage_count":2,"meta_data":[
            {"key":"_ccm_collaborator_user_id","value":"{{proprietarioWp}}"},{"key":"_ccm_coupon_kind","value":"affiliate_cliente"}]}
        """).RootElement.Clone();

    [Fact]
    public async Task La_sincronizzazione_importa_i_coupon_partner_e_ne_crea_i_collaboratori()
    {
        var c = await Admin();
        _app.Woo.Coupon.Add(CouponWoo(10, "bianchi15", "15", 77));
        _app.Woo.Coupon.Add(JsonDocument.Parse("""{"id":11,"code":"natale","discount_type":"percent","amount":"5","meta_data":[]}""").RootElement.Clone());
        _app.Woo.Risorse["customers/77"] = JsonDocument.Parse("""{"id":77,"email":"Anna.Bianchi@Test.it","first_name":"Anna","last_name":"Bianchi"}""").RootElement.Clone();

        var r = await c.InviaFormMultiplo("/Integrazioni", "/Integrazioni/Sincronizza", [new("ambito", "Tutto")]);
        var testo = await r.Testo();
        Assert.Contains("WooCommerce 1 coupon nuovi e 0 aggiornati", testo);
        Assert.Contains("collaboratori 1 creati e 0 collegati, 1 coupon assegnati", testo);

        var coupon = await CouponDb("BIANCHI15");
        Assert.False(await _app.ConDb(db => db.Coupon.AnyAsync(x => x.Codice == "NATALE")));
        var anna = await _app.ConDb(db => db.Collaboratori.SingleAsync(x => x.IdUtenteWordPress == 77));
        Assert.Equal("anna.bianchi@test.it", anna.Email);
        Assert.Equal(TipoCollaboratore.Affiliato, anna.Tipo);
        Assert.Equal(anna.Id, coupon.ProprietarioId);
        Assert.Equal(2, coupon.UtilizziEsterni);

        // Con un proprietario il coupon lo governa il portale: un nuovo valore su WooCommerce non lo cambia.
        _app.Woo.Coupon[0] = CouponWoo(10, "bianchi15", "40", 77);
        await c.InviaFormMultiplo("/Integrazioni", "/Integrazioni/Sincronizza", [new("ambito", "Coupon")]);
        Assert.Equal(15, (await CouponDb("BIANCHI15")).Sconto);
    }

    private static string FirmaWoo(string corpo) =>
        Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(AppFactory.SegretoWoo), Encoding.UTF8.GetBytes(corpo)));

    private static HttpRequestMessage WebhookWoo(string corpo, string argomento, string? consegna, string? firma = null)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/woocommerce") { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
        r.Headers.Add("X-WC-Webhook-Signature", firma ?? FirmaWoo(corpo));
        r.Headers.Add("X-WC-Webhook-Topic", argomento);
        if (consegna is not null) r.Headers.Add("X-WC-Webhook-Delivery-ID", consegna);
        return r;
    }

    private async Task ElaboraTutti() => await _app.ConDb(async db =>
    {
        var elaborazione = _app.Services.GetRequiredService<ElaborazioneWebhook>();
        foreach (var id in await db.EventiWebhook.Where(e => e.Stato == StatoEvento.Ricevuto).Select(e => e.Id).ToListAsync())
            await elaborazione.ElaboraAsync(id, CancellationToken.None);
        return 0;
    });

    private Task<List<EventoWebhook>> Eventi() => _app.ConDb(db => db.EventiWebhook.AsNoTracking().OrderBy(e => e.RicevutoIl).ToListAsync());

    [Fact]
    public async Task Il_webhook_di_WooCommerce_salva_l_evento_firmato_e_lo_elabora_dopo()
    {
        var client = _app.CreateClient();
        var corpo = CouponWoo(10, "verdi5", "5", 90).GetRawText();
        var r = await client.SendAsync(WebhookWoo(corpo, "coupon.updated", "d-1"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("\"received\":true", await r.Content.ReadAsStringAsync());

        // La stessa consegna una seconda volta conta una volta sola.
        r = await client.SendAsync(WebhookWoo(corpo, "coupon.updated", "d-1"));
        Assert.Contains("duplicate", await r.Content.ReadAsStringAsync());
        Assert.Single(await Eventi());

        await ElaboraTutti();
        var evento = Assert.Single(await Eventi());
        Assert.Equal(StatoEvento.Elaborato, evento.Stato);
        Assert.Equal(EventoWebhook.PayloadRimosso, evento.Payload);
        Assert.Equal(5, (await CouponDb("VERDI5")).Sconto);

        // Ordini: li elabora il motore (qui il coupon non ha proprietario: nessuna vendita). Senza id di consegna, uno ricavato dal contenuto.
        var ordine = """{"id":1001,"status":"processing","coupon_lines":[{"code":"verdi5"}]}""";
        await client.SendAsync(WebhookWoo(ordine, "order.created", null));
        await client.SendAsync(WebhookWoo(ordine, "order.created", null));
        await ElaboraTutti();
        var elaborato = Assert.Single(await Eventi(), e => e.Tipo == "order.created");
        Assert.Equal(StatoEvento.Elaborato, elaborato.Stato);
        Assert.StartsWith("sha256:", elaborato.IdEsterno);
        Assert.Equal(EventoWebhook.PayloadRimosso, elaborato.Payload);
        Assert.False(await _app.ConDb(db => db.Vendite.AnyAsync()));

        await client.SendAsync(WebhookWoo("""{"id":5}""", "product.updated", "d-3"));
        await ElaboraTutti();
        Assert.Equal(StatoEvento.Ignorato, Assert.Single(await Eventi(), e => e.Tipo == "product.updated").Stato);
    }

    [Fact]
    public async Task Gli_ordini_che_non_riguardano_il_portale_si_scartano_senza_salvarli()
    {
        var client = _app.CreateClient();
        await client.SendAsync(WebhookWoo(CouponWoo(10, "verdi5", "5", 90).GetRawText(), "coupon.updated", "d-1"));
        await ElaboraTutti();

        // Senza il filtro del connettore PHP arrivano tutti gli ordini: uno senza coupon partner non lascia traccia.
        var estraneo = """{"id":2001,"status":"processing","billing":{"email":"cliente@test.it"},"coupon_lines":[{"code":"natale"}],"line_items":[{"product_id":10}]}""";
        var r = await client.SendAsync(WebhookWoo(estraneo, "order.created", "d-2"));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("\"ignored\":true", await r.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await Eventi(), e => e.Tipo == "order.created");

        // Con un coupon partner (maiuscole o minuscole) si salva, e così l'ordine arricchito dal connettore finché c'è il plugin.
        await client.SendAsync(WebhookWoo("""{"id":2002,"status":"processing","coupon_lines":[{"code":"VERDI5"}]}""", "order.created", "d-3"));
        await client.SendAsync(WebhookWoo("""{"id":2003,"status":"processing","coupon_lines":[],"consulens_subscription_attributions":[{"subscriptionId":7,"firstOrderId":2000,"couponCode":"verdi5"}]}""",
            "order.updated", "d-4"));
        Assert.Equal(["d-3", "d-4"], (await Eventi()).Where(e => e.Tipo.StartsWith("order.", StringComparison.Ordinal)).Select(e => e.IdEsterno).Order());

        // I coupon dei codici delle campagne li crea il portale: i loro eventi non servono.
        r = await client.SendAsync(WebhookWoo("""{"id":900,"code":"rev-sabcdefghjk","discount_type":"percent","amount":"100","meta_data":[]}""", "coupon.created", "d-5"));
        Assert.Contains("\"ignored\":true", await r.Content.ReadAsStringAsync());
        Assert.DoesNotContain(await Eventi(), e => e.IdEsterno == "d-5");
    }

    [Fact]
    public async Task I_webhook_del_negozio_li_crea_il_portale_e_riprende_quelli_del_connettore()
    {
        var c = await Admin();
        // Il connettore PHP aveva creato il webhook degli ordini, più un doppione attivo verso un altro indirizzo.
        _app.Woo.Webhook.Add(JsonDocument.Parse("""{"id":31,"name":"Consulens Portal - order.created","topic":"order.created","status":"active","delivery_url":"https://vecchio.test/api/webhooks/woocommerce"}""").RootElement.Clone());
        _app.Woo.Webhook.Add(JsonDocument.Parse("""{"id":32,"name":"Consulens Portal - order.created","topic":"order.created","status":"active","delivery_url":"https://altro.test/api/webhooks/woocommerce"}""").RootElement.Clone());
        _app.Woo.Webhook.Add(JsonDocument.Parse("""{"id":40,"name":"Spedizioni","topic":"order.created","status":"active","delivery_url":"https://corriere.test/hook"}""").RootElement.Clone());

        var pagina = await (await c.GetAsync("/Integrazioni?verifica=true")).Testo();
        Assert.Contains("http://localhost/api/webhooks/woocommerce", pagina);
        Assert.Contains("Mancante", pagina);
        Assert.Contains("1 doppioni", pagina);

        var r = await c.InviaForm("/Integrazioni?verifica=true", "/Integrazioni/AllineaWebhook", new() { ["indirizzo"] = "http://localhost/api/webhooks/woocommerce" });
        Assert.Contains("4 creati, 1 aggiornati e attivi, 1 doppioni messi in pausa", await r.Testo());
        var scritture = _app.Woo.Scritture.Where(x => x.Percorso.StartsWith("webhooks", StringComparison.Ordinal)).ToList();
        // Il primo dei due del connettore si riattiva con indirizzo e segreto del portale, l'altro va in pausa; quello di terzi non si tocca.
        var ripreso = JsonDocument.Parse(Assert.Single(scritture, x => x.Percorso == "webhooks/31").Corpo).RootElement;
        Assert.Equal(("active", "http://localhost/api/webhooks/woocommerce", AppFactory.SegretoWoo),
            (ripreso.GetProperty("status").GetString(), ripreso.GetProperty("delivery_url").GetString(), ripreso.GetProperty("secret").GetString()));
        Assert.Equal("paused", JsonDocument.Parse(Assert.Single(scritture, x => x.Percorso == "webhooks/32").Corpo).RootElement.GetProperty("status").GetString());
        Assert.DoesNotContain(scritture, x => x.Percorso == "webhooks/40");
        var creati = scritture.Where(x => x.Percorso == "webhooks").Select(x => JsonDocument.Parse(x.Corpo).RootElement).ToList();
        Assert.Equal(["coupon.created", "coupon.deleted", "coupon.updated", "order.updated"], creati.Select(x => x.GetProperty("topic").GetString()).Order());
        Assert.All(creati, x => Assert.Equal(("active", "Consulens Portal - " + x.GetProperty("topic").GetString()),
            (x.GetProperty("status").GetString(), x.GetProperty("name").GetString())));

        // Un indirizzo diverso da quello mostrato (la pagina era vecchia) non cambia nulla.
        var prima = _app.Woo.Scritture.Count;
        r = await c.InviaForm("/Integrazioni?verifica=true", "/Integrazioni/AllineaWebhook", new() { ["indirizzo"] = "https://altrove.test/api/webhooks/woocommerce" });
        Assert.Contains("è cambiato nel frattempo", await r.Testo());
        Assert.Equal(prima, _app.Woo.Scritture.Count);
    }

    [Fact]
    public async Task Con_i_plugin_il_questionario_del_portale_non_risponde_e_le_origini_vengono_dal_negozio()
    {
        // Modalità Plugin (quella di oggi): il questionario lo fa ancora il plugin.
        var r = await _app.CreateClient().PostAsync("/api/questionario-revolut",
            new StringContent("""{"code":"REV-SABCDEFGHJK","need":"switch","selection":"ordinario"}""", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Contains("Questionario non disponibile", await r.Content.ReadAsStringAsync());

        var config = Microsoft.Extensions.Configuration.MemoryConfigurationBuilderExtensions.AddInMemoryCollection(
            new Microsoft.Extensions.Configuration.ConfigurationBuilder(),new Dictionary<string, string?> { ["WooCommerce:Url"] = "https://consulens.online/negozio/" }).Build();
        Assert.Equal(["https://consulens.online"], CP.Web.Controllers.Questionario.Origini(config));
    }

    [Theory]
    [InlineData("https://partner.esempio.it/api/webhooks/woocommerce", true)]
    [InlineData("http://127.0.0.1:8080/api/webhooks/woocommerce", true)]
    [InlineData("http://partner.esempio.it/api/webhooks/woocommerce", false)]
    [InlineData("https://partner.esempio.it/altro", false)]
    [InlineData("https://utente:pw@partner.esempio.it/api/webhooks/woocommerce", false)]
    public void L_indirizzo_dei_webhook_vuole_HTTPS_tranne_sul_computer_stesso(string indirizzo, bool valido) =>
        Assert.Equal(valido, WebhookWooCommerce.IndirizzoValido(indirizzo));

    [Fact]
    public async Task Con_l_indirizzo_pubblico_configurato_webhook_e_script_della_landing_non_dipendono_dalla_richiesta()
    {
        using var app = new AppFactory { UrlPubblico = "https://partner.esempio.it/", CampagneNative = true };
        var email = $"admin{Guid.NewGuid():N}@test.it";
        await app.CreaAmministratore(email);
        var c = app.CreateClient();
        await c.Accedi(email);
        Assert.Contains("https://partner.esempio.it/api/webhooks/woocommerce", await (await c.GetAsync("/Integrazioni")).Testo());
        Assert.Contains("<script src=\"https://partner.esempio.it/js/questionario-revolut.js\"", await (await c.GetAsync("/Campagne")).Testo());
    }

    [Fact]
    public async Task Il_webhook_di_WooCommerce_rifiuta_le_firme_sbagliate_e_risponde_al_ping()
    {
        var client = _app.CreateClient();
        var r = await client.SendAsync(WebhookWoo("""{"id":1}""", "order.created", "d-9", firma: "firma-falsa"));
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);

        var ping = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/woocommerce") { Content = new StringContent("webhook_id=12", Encoding.UTF8, "application/x-www-form-urlencoded") };
        r = await client.SendAsync(ping);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("\"ping\":true", await r.Content.ReadAsStringAsync());

        r = await client.SendAsync(WebhookWoo("non json", "order.created", "d-10"));
        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Empty(await Eventi());
    }

    private static HttpRequestMessage WebhookStripe(string corpo, string? segreto = null)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var firma = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(segreto ?? AppFactory.SegretoStripe), Encoding.UTF8.GetBytes($"{t}.{corpo}")));
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/stripe") { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
        r.Headers.Add("Stripe-Signature", $"t={t},v1={firma}");
        return r;
    }

    [Fact]
    public async Task Il_webhook_di_Stripe_verifica_la_firma_e_passa_i_pagamenti_al_motore()
    {
        var client = _app.CreateClient();
        var corpo = """{"id":"evt_1","object":"event","api_version":"2025-01-27","created":1764000000,"type":"invoice.paid","data":{"object":{"id":"in_1","object":"invoice"}}}""";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(WebhookStripe(corpo, "whsec_altro"))).StatusCode);

        var r = await client.SendAsync(WebhookStripe(corpo));
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await ElaboraTutti();
        var evento = Assert.Single(await Eventi());
        Assert.Equal(("evt_1", StatoEvento.Elaborato), (evento.IdEsterno, evento.Stato)); // una fattura che non è un rinnovo: nessuna vendita
    }

    [Fact]
    public async Task Un_evento_andato_in_errore_si_riprova_dalla_pagina_Integrazioni()
    {
        var c = await Admin();
        // Un coupon con un codice non valido fa fallire l'elaborazione.
        await _app.CreateClient().SendAsync(WebhookWoo(CouponWoo(10, "codice non valido", "5", 90).GetRawText(), "coupon.created", "d-1"));
        await ElaboraTutti();
        var evento = Assert.Single(await Eventi());
        Assert.Equal(StatoEvento.Errore, evento.Stato);

        var pagina = await (await c.GetAsync("/Integrazioni")).Testo();
        Assert.Contains("coupon.created", pagina);
        Assert.Contains("Riprova", pagina);
        var r = await c.InviaForm("/Integrazioni", $"/Integrazioni/Riprova/{evento.Id}", []);
        Assert.Contains("Evento rimesso in coda", await r.Testo());
        Assert.Equal(StatoEvento.Ricevuto, Assert.Single(await Eventi()).Stato);
    }

    [Fact]
    public async Task La_segnalazione_usa_il_coupon_di_segnalazione_predefinito()
    {
        var c = await Admin();
        var mario = await Collaboratore();
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", Form(mario.Id, "ROSSI-CLIENTI"));
        var lead1 = Form(mario.Id, "ROSSI-LEAD-A");
        lead1[2] = new("Tipo", "Segnalazione");
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", lead1);
        var lead2 = Form(mario.Id, "ROSSI-LEAD-B");
        lead2[2] = new("Tipo", "Segnalazione");
        lead2.Add(new("PredefinitoPerLead", "true"));
        await c.InviaFormMultiplo("/Coupon/Nuovo", "/Coupon/Nuovo", lead2);

        var collaboratore = await _app.ConDb(db => db.Collaboratori.SingleAsync(x => x.Id == mario.Id));
        var s = await _app.ConServizio<ServizioSegnalazioni, Segnalazione>(x =>
            x.CreaAsync(collaboratore, new("Luca", "Verdi", "luca@test.it", null, null, null, "Tenuta contabile", null), consenso: true));
        Assert.Equal((await CouponDb("ROSSI-LEAD-B")).Id, s.CouponId);

        var pagina = await (await c.GetAsync($"/Segnalazioni/Dettaglio/{s.Id}")).Testo();
        Assert.Contains("ROSSI-LEAD-B", pagina);
    }

    [Fact]
    public async Task L_analisi_del_PDF_propone_una_regola_per_prodotto_senza_salvarla()
    {
        var c = await Admin();
        var servizio = ServiziCatalogo.Noti.First();
        _app.Catalogo.Voci.Add(new VoceCatalogo("product:42", 42, null, "Contabilità Plus", "", "Contabilità Plus", "300", false, [], servizio));
        _app.Analisi.Risultato = new AnalisiContratto(true,
            [new VoceAnalisi(servizio.Chiave, "", ModoValore.Fisso, 40, 60, null, null, null, null, null, null, 0.8m, "Tabella compensi, riga 1")],
            ["Una tabella non era leggibile."]);

        var pagina = await (await c.GetAsync("/RegoleEconomiche/Nuova")).Testo();
        Assert.Contains("Compila dal PDF del contratto", pagina);
        var r = await c.InviaFormConFile("/RegoleEconomiche/Nuova", "/RegoleEconomiche/Analizza", [], "pdf", "accordo.pdf", "%PDF-1.7\n"u8.ToArray());
        var testo = await r.Testo();
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Contains("Proposta dall'analisi del PDF", testo);
        Assert.Contains("Una tabella non era leggibile.", testo);
        Assert.Contains("Tabella compensi, riga 1", testo);
        Assert.Contains("name=\"Righe[0].ProdottoId\" value=\"42\"", testo);
        Assert.Equal("accordo.pdf", _app.Analisi.UltimoFile);
        Assert.False(await _app.ConDb(db => db.RegoleEconomiche.AnyAsync()));
    }
}
