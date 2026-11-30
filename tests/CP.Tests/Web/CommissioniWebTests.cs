using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CP.Domain.Accessi;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Tests.Domain;
using CP.Web.Infrastruttura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>
/// Il motore delle commissioni nell'app completa: webhook e sincronizzazione che registrano le vendite, commissioni dirette e
/// di rete, sospensione (A2), rimborsi Stripe (A1), ricalcoli, approvazione e pagamento, pagamenti mensili, attribuzioni.
/// </summary>
public sealed class CommissioniWebTests : IDisposable
{
    private static readonly DateTime Inizio = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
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

    private sealed record Rete(Collaboratore Mario, Collaboratore Luca, RegolaEconomica RegolaMario, Coupon Coupon);

    private static RegolaEconomica PerProdotto(string nome, decimal diretto, decimal lead, decimal reteDiretto, decimal reteLead) =>
        new(new DatiRegola(nome, TipoCalcolo.PerProdotto, null, true, null,
            [new RigaProdotto(10, null, "Contabilità", null, ModoValore.Fisso, Fatturazione.Manuale, [],
                new ImportiRiga(diretto, lead, diretto, lead, reteDiretto, reteLead, reteDiretto, reteLead))], false, true), DateTime.UtcNow);

    /// <summary>Mario (coupon ROSSI10, 30 € diretti) con superiore Luca (8 € di rete), entrambi con contratto attivo dal 2026.</summary>
    private Task<Rete> Prepara(TipoCoupon tipo = TipoCoupon.Cliente) => _app.ConDb(async db =>
    {
        var adesso = DateTime.UtcNow;
        var luca = new Collaboratore("Luca Bianchi", "luca.bianchi@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, adesso);
        var mario = new Collaboratore("Mario Rossi", "mario.rossi@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, adesso);
        mario.ImpostaSuperiore(luca.Id, new Dictionary<Guid, Guid?> { [luca.Id] = null, [mario.Id] = null }, adesso);
        var regolaMario = PerProdotto("Partner Mario", 30, 40, 5, 7);
        var regolaLuca = PerProdotto("Partner Luca", 50, 60, 8, 12);
        db.AddRange(luca, mario, regolaMario, regolaLuca);
        foreach (var (c, r) in new[] { (mario, regolaMario), (luca, regolaLuca) })
            db.Contratti.Add(new Contratto(c.Id, new DatiContratto($"C-{c.Nome[..4].ToUpperInvariant()}", "Partnership", StatoContratto.FirmatoAttivo, r.Id,
                Inizio, null, false, false, null, ModalitaRinnovo.Manuale, 0, null), adesso));
        var coupon = new Coupon(CouponTests.Dati(codice: tipo == TipoCoupon.Segnalazione ? "SEGNALAZIONEROSSI" : "ROSSI10", tipo: tipo), mario, adesso);
        coupon.Collegamento(Piattaforma.Stripe).Sincronizzato("coupon_rossi", "promo_rossi", null, 0, adesso);
        db.Coupon.Add(coupon);
        await db.SaveChangesAsync();
        return new Rete(mario, luca, regolaMario, coupon);
    });

    private static string Ordine(long id, string stato, string? coupon, string extra = "") => $$"""
        {"id":{{id}},"status":"{{stato}}","currency":"EUR","total":"115.90","discount_total":"10.00",
         "date_paid_gmt":"2026-03-15T09:00:00","date_created_gmt":"2026-03-15T08:59:00",
         "billing":{"first_name":"Cliente","last_name":"Prova","email":"cliente@test.it"},
         "coupon_lines":[{{(coupon is null ? "" : $"{{\"code\":\"{coupon}\"}}")}}],
         "line_items":[{"product_id":10,"variation_id":0,"name":"Contabilità","quantity":1,"total":"90.00"}],
         "meta_data":[]{{extra}}}
        """;

    private static HttpRequestMessage WebhookWoo(string corpo, string argomento, string consegna)
    {
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/woocommerce") { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
        r.Headers.Add("X-WC-Webhook-Signature", Convert.ToBase64String(HMACSHA256.HashData(Encoding.UTF8.GetBytes(AppFactory.SegretoWoo), Encoding.UTF8.GetBytes(corpo))));
        r.Headers.Add("X-WC-Webhook-Topic", argomento);
        r.Headers.Add("X-WC-Webhook-Delivery-ID", consegna);
        return r;
    }

    private static HttpRequestMessage WebhookStripe(string corpo)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var firma = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(AppFactory.SegretoStripe), Encoding.UTF8.GetBytes($"{t}.{corpo}")));
        var r = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/stripe") { Content = new StringContent(corpo, Encoding.UTF8, "application/json") };
        r.Headers.Add("Stripe-Signature", $"t={t},v1={firma}");
        return r;
    }

    private async Task Invia(HttpRequestMessage richiesta)
    {
        var r = await _app.CreateClient().SendAsync(richiesta);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        await _app.ConDb(async db =>
        {
            var elaborazione = _app.Services.GetRequiredService<ElaborazioneWebhook>();
            foreach (var id in await db.EventiWebhook.Where(e => e.Stato == StatoEvento.Ricevuto).Select(e => e.Id).ToListAsync())
                await elaborazione.ElaboraAsync(id, CancellationToken.None);
            return 0;
        });
    }

    private Task<List<Commissione>> Commissioni() => _app.ConDb(db => db.Commissioni.AsNoTracking().OrderBy(k => k.Tipo).ThenBy(k => k.Importo).ToListAsync());

    [Fact]
    public async Task Un_ordine_con_coupon_partner_genera_la_commissione_diretta_e_quella_di_rete()
    {
        var c = await Admin();
        var rete = await Prepara();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));

        var vendita = await _app.ConDb(db => db.Vendite.AsNoTracking().SingleAsync());
        Assert.Equal((rete.Mario.Id, rete.Coupon.Id, 115.90m, 90m), (vendita.CollaboratoreId!.Value, vendita.CouponId!.Value, vendita.Totale, vendita.Base));
        var k = await Commissioni();
        Assert.Equal(2, k.Count);
        Assert.Equal((rete.Mario.Id, 30m, TipoCommissione.Diretta), (k[0].BeneficiarioId, k[0].Importo, k[0].Tipo));
        Assert.Equal((rete.Luca.Id, 8m, TipoCommissione.Rete), (k[1].BeneficiarioId, k[1].Importo, k[1].Tipo));
        Assert.All(k, x => Assert.Equal(StatoCommissione.InAttesa, x.Stato));
        Assert.Equal(StatoEvento.Elaborato, (await _app.ConDb(db => db.EventiWebhook.SingleAsync())).Stato);

        var elenco = await (await c.GetAsync("/Vendite")).Testo();
        Assert.Contains("WooCommerce #3001", elenco);
        var dettaglio = await (await c.GetAsync($"/Vendite/Dettaglio/{vendita.Id}")).Testo();
        Assert.Contains("Retrocessione rete da Mario Rossi.", dettaglio);
        Assert.Contains("ROSSI10", dettaglio);
    }

    [Fact]
    public async Task A2_un_ordine_in_sospeso_sospende_le_commissioni_che_riprendono_quando_torna_pagabile()
    {
        var c = await Admin();
        var rete = await Prepara(TipoCoupon.Segnalazione);
        await Invia(WebhookWoo(Ordine(3001, "processing", "segnalazionerossi"), "order.created", "d-1"));
        Assert.Equal([40m, 12m], (await Commissioni()).Select(k => k.Importo).Order().Reverse()); // lead
        var diretta = (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id);
        await c.InviaFormMultiplo("/Commissioni", "/Commissioni/Approva", [new("ids", diretta.Id.ToString())]);

        await Invia(WebhookWoo(Ordine(3001, "on-hold", "segnalazionerossi"), "order.updated", "d-2"));
        Assert.All(await Commissioni(), k => Assert.True(k.Sospesa));
        Assert.Equal(StatoCommissione.DaPagare, (await Commissioni()).Single(k => k.Id == diretta.Id).Stato);
        var r = await c.InviaFormMultiplo("/Commissioni", "/Commissioni/Paga", [new("ids", diretta.Id.ToString()), new("pagataIl", "2026-11-30"), new("riferimento", "BONIFICO-1")]);
        Assert.Contains("Nessuna delle commissioni scelte è pronta per il pagamento", await r.Testo());

        await Invia(WebhookWoo(Ordine(3001, "completed", "segnalazionerossi"), "order.updated", "d-3"));
        var dopo = await Commissioni();
        Assert.All(dopo, k => Assert.False(k.Sospesa));
        Assert.Equal(StatoCommissione.DaPagare, dopo.Single(k => k.Id == diretta.Id).Stato);
    }

    [Fact]
    public async Task Pagamento_Stripe_con_codice_partner_e_rimborso_parziale_che_la_sincronizzazione_non_cancella()
    {
        var rete = await Prepara();
        await _app.ConDb(async db =>
        {
            var r = await db.RegoleEconomiche.SingleAsync(x => x.Id == rete.RegolaMario.Id);
            r.Aggiorna(new DatiRegola("Partner Mario", TipoCalcolo.Percentuale, 10, false, null, [], false, true), DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });
        var sessione = """
            {"id":"cs_1","object":"checkout.session","amount_subtotal":11111,"amount_total":12200,"total_details":{"amount_tax":2200,"amount_shipping":0},
             "currency":"eur","payment_status":"paid","created":1773565200,"customer_details":{"email":"cliente@test.it","name":"Cliente Prova"},
             "payment_intent":"pi_1","subscription":null,"discounts":[{"promotion_code":{"id":"promo_rossi","code":"ROSSI10"}}]}
            """;
        _app.Stripe.Oggetti["cs_1"] = JsonDocument.Parse(sessione).RootElement.Clone();
        await Invia(WebhookStripe("""{"id":"evt_1","object":"event","api_version":"2025-01-27","created":1773565200,"type":"checkout.session.completed","data":{"object":{"id":"cs_1","object":"checkout.session"}}}"""));
        var k = Assert.Single(await Commissioni());
        Assert.Equal(10m, k.Importo); // A3: 10 % di 100 € (122 € pagati meno 22 € di IVA)

        await Invia(WebhookStripe("""{"id":"evt_2","object":"event","api_version":"2025-01-27","created":1773565300,"type":"charge.refunded","data":{"object":{"id":"ch_1","object":"charge","payment_intent":"pi_1","amount":12200,"amount_refunded":3660,"refunded":false}}}"""));
        k = Assert.Single(await Commissioni());
        Assert.Equal((7m, StatoCommissione.InAttesa), (k.Importo, k.Stato));

        // La sincronizzazione rilegge la sessione, ancora "paid": il rimborso resta (A1).
        await _app.ConServizio<SincronizzazioneIntegrazioni, object?>(async s => await s.EseguiAsync(AmbitoSincronizzazione.Vendite));
        Assert.Equal(7m, Assert.Single(await Commissioni()).Importo);
    }

    [Fact]
    public async Task Con_il_motore_sospeso_gli_ordini_restano_in_attesa_con_i_loro_dati()
    {
        _app.MotoreSospeso = true;
        await Prepara();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));
        var evento = await _app.ConDb(db => db.EventiWebhook.AsNoTracking().SingleAsync());
        Assert.Equal(StatoEvento.InAttesaMotore, evento.Stato);
        Assert.Contains("ROSSI10", evento.Payload.ToUpperInvariant());
        Assert.Empty(await Commissioni());
    }

    [Fact]
    public async Task La_sincronizzazione_prende_anche_i_rinnovi_ereditati_e_riprova_gli_ordini_in_errore()
    {
        var c = await Admin();
        var rete = await Prepara();
        var periodo = """,{"productId":10,"variationId":0,"months":12,"startedAt":"2025-03-15T08:59:00Z","periodAt":"2026-03-15T08:59:00Z"}""";
        _app.Woo.Ordini.Add(JsonDocument.Parse(Ordine(3001, "completed", "rossi10")).RootElement.Clone());
        // A6: rinnovo senza coupon nelle righe, con il coupon ereditato dall'abbonamento.
        _app.Woo.Ordini.Add(JsonDocument.Parse(Ordine(3002, "processing", null,
            $$""","consulens_subscription_attributions":[{"subscriptionId":700,"firstOrderId":2990,"couponCode":"ROSSI10"}],"consulens_commission_periods":[{{periodo[1..]}}]""")).RootElement.Clone());
        // Rata mensile ricorrente senza decorrenza: errore, va riprovata.
        _app.Woo.Ordini.Add(JsonDocument.Parse(Ordine(3003, "processing", "rossi10", ""","meta_data":[{"key":"_subscription_renewal","value":"700"}]""".Replace(",\"meta_data\":[]", ""))).RootElement.Clone());
        _app.Woo.Ordini.Add(JsonDocument.Parse(Ordine(3004, "processing", "natale")).RootElement.Clone());

        var r = await c.InviaFormMultiplo("/Integrazioni", "/Integrazioni/Sincronizza", [new("ambito", "Vendite")]);
        var testo = await r.Testo();
        Assert.Contains("vendite WooCommerce 3 registrate e 1 senza coupon partner", testo);
        Assert.Equal(3, await _app.ConDb(db => db.Vendite.CountAsync()));
        var rinnovo = await _app.ConDb(db => db.Vendite.AsNoTracking().SingleAsync(v => v.IdEsterno == "3002"));
        Assert.True(rinnovo.Ricorrente);
        Assert.Equal(rete.Mario.Id, rinnovo.CollaboratoreId);
        Assert.Contains(_app.Woo.Elenchi, p => p.StartsWith("orders?orderby=date&order=asc", StringComparison.Ordinal));
        Assert.Empty(await _app.ConDb(db => db.VenditeDaRiprovare.ToListAsync()));
    }

    [Fact]
    public async Task Un_ordine_che_non_si_registra_resta_da_riprovare_e_si_riprova_alla_sincronizzazione_successiva()
    {
        var c = await Admin();
        await Prepara();
        // Una rata mensile ricorrente senza decorrenza non si calcola: il connettore va aggiornato.
        var automatica = new RigaProdotto(20, null, "Contabilità mensile", null, ModoValore.Fisso, Fatturazione.Automatica,
            [new VarianteFatturazione(21, "Mensile", 1)], new ImportiRiga(120, 120, 120, 120, 0, 0, 0, 0));
        await _app.ConDb(async db =>
        {
            var r = await db.RegoleEconomiche.SingleAsync(x => x.Nome == "Partner Mario");
            r.Aggiorna(new DatiRegola("Partner Mario", TipoCalcolo.PerProdotto, null, true, null, [automatica], false, true), DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });
        var senzaDecorrenza = Ordine(3005, "processing", "rossi10").Replace("\"product_id\":10,\"variation_id\":0", "\"product_id\":20,\"variation_id\":21")
            .Replace("\"meta_data\":[]", "\"meta_data\":[{\"key\":\"_subscription_renewal\",\"value\":\"700\"}]");
        _app.Woo.Ordini.Add(JsonDocument.Parse(senzaDecorrenza).RootElement.Clone());
        await c.InviaFormMultiplo("/Integrazioni", "/Integrazioni/Sincronizza", [new("ambito", "Vendite")]);
        var errore = Assert.Single(await _app.ConDb(db => db.VenditeDaRiprovare.AsNoTracking().ToListAsync()));
        Assert.Contains("Decorrenza mancante", errore.Errore);
        Assert.False(await _app.ConDb(db => db.Vendite.AnyAsync()));
        Assert.Contains("Vendite da riprovare", await (await c.GetAsync("/Integrazioni")).Testo());

        // Il connettore aggiornato manda la decorrenza: alla sincronizzazione dopo la vendita entra.
        _app.Woo.Ordini.Clear();
        _app.Woo.Risorse["orders/3005"] = JsonDocument.Parse(senzaDecorrenza.Replace("\"meta_data\":[", "\"consulens_commission_periods\":[{\"productId\":20,\"variationId\":21,\"months\":1,\"startedAt\":\"2026-01-15T08:59:00Z\",\"periodAt\":\"2026-03-15T08:59:00Z\"}],\"meta_data\":[")).RootElement.Clone();
        await c.InviaFormMultiplo("/Integrazioni", "/Integrazioni/Sincronizza", [new("ambito", "Vendite")]);
        Assert.Empty(await _app.ConDb(db => db.VenditeDaRiprovare.ToListAsync()));
        Assert.Equal(10m, (await Commissioni()).Single(k => k.Tipo == TipoCommissione.Diretta).Importo); // 120 × 1/12, prima annualità
    }

    [Fact]
    public async Task Approvazione_e_pagamento_in_blocco_e_una_pagata_non_si_elimina()
    {
        var c = await Admin();
        await Prepara();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));
        var ids = (await Commissioni()).Select(k => new KeyValuePair<string, string>("ids", k.Id.ToString())).ToList();

        var r = await c.InviaFormMultiplo("/Commissioni", "/Commissioni/Approva", ids.ToList());
        Assert.Contains("Approvate 2 commissioni su 2 scelte.", await r.Testo());
        r = await c.InviaFormMultiplo("/Commissioni", "/Commissioni/Paga", [.. ids, new("pagataIl", "2026-11-30"), new("riferimento", "BONIFICO-NOV"), new("note", "Saldo")]);
        Assert.Contains("Segnate pagate 2 commissioni", await r.Testo());
        var pagate = await Commissioni();
        Assert.All(pagate, k => Assert.Equal((StatoCommissione.Pagata, "BONIFICO-NOV"), (k.Stato, k.RiferimentoPagamento)));

        r = await c.InviaForm($"/Commissioni/Modifica/{pagate[0].Id}", $"/Commissioni/Elimina/{pagate[0].Id}", []);
        Assert.Contains("Una commissione pagata non può essere eliminata", await r.Testo());
    }

    [Fact]
    public async Task Una_commissione_corretta_a_mano_non_cambia_con_i_ricalcoli()
    {
        var c = await Admin();
        var rete = await Prepara();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));
        var dirett = (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id);

        var r = await c.InviaFormMultiplo($"/Commissioni/Modifica/{dirett.Id}", $"/Commissioni/Modifica/{dirett.Id}",
            [new("BeneficiarioId", rete.Mario.Id.ToString()), new("Importo", "35"), new("Valuta", "EUR"), new("Stato", "InAttesa"), new("Motivo", "Accordo speciale")]);
        Assert.Contains("da ora è manuale", await r.Testo());
        await c.InviaForm($"/Vendite/Dettaglio/{dirett.VenditaId}", $"/Vendite/Ricalcola/{dirett.VenditaId}", []);
        var dopo = (await Commissioni()).Single(k => k.Id == dirett.Id);
        Assert.Equal((35m, true), (dopo.Importo, dopo.Manuale));

        // Commissione senza vendita: un bonus.
        r = await c.InviaFormMultiplo("/Commissioni/Nuova", "/Commissioni/Nuova",
            [new("BeneficiarioId", rete.Luca.Id.ToString()), new("Importo", "50"), new("Valuta", "EUR"), new("Stato", "DaPagare"), new("Motivo", "Bonus")]);
        Assert.Contains("Commissione salvata.", await r.Testo());
        Assert.Contains(await Commissioni(), k => k.Tipo == TipoCommissione.Manuale && k.Importo == 50 && k.VenditaId == null);
    }

    [Fact]
    public async Task Cambiare_la_regola_ricalcola_le_commissioni_in_attesa_e_disattivarla_le_annulla_con_avviso()
    {
        var c = await Admin();
        var rete = await Prepara();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CP.Infrastructure.Persistence.AppDbContext>();
            var regole = scope.ServiceProvider.GetRequiredService<ServizioRegole>();
            var regola = await db.RegoleEconomiche.SingleAsync(r => r.Id == rete.RegolaMario.Id);
            await regole.AggiornaAsync(regola, new DatiRegola("Partner Mario", TipoCalcolo.PerProdotto, null, true, null,
                [new RigaProdotto(10, null, "Contabilità", null, ModoValore.Fisso, Fatturazione.Manuale, [], new ImportiRiga(33, 40, 33, 40, 5, 7, 5, 7))], false, true));
        }
        Assert.Equal(33m, (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id).Importo);

        var scheda = await (await c.GetAsync($"/RegoleEconomiche/Modifica/{rete.RegolaMario.Id}")).Testo();
        Assert.Contains("Verranno annullate 1 commissioni in attesa (33,00 €)", scheda);
        await c.InviaForm($"/RegoleEconomiche/Modifica/{rete.RegolaMario.Id}", $"/RegoleEconomiche/Disattiva/{rete.RegolaMario.Id}", []);
        var annullata = (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id);
        Assert.Equal((StatoCommissione.Annullata, MotoreCommissioni.MotivoRegolaNonAttiva), (annullata.Stato, annullata.Motivo));
    }

    [Fact]
    public async Task I_pagamenti_mensili_segnano_pagate_le_competenze_dei_mesi_scaduti_del_beneficiario_configurato()
    {
        var rete = await Prepara();
        _app.BeneficiarioMensile = rete.Mario.Id;
        var c = await Admin();
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10"), "order.created", "d-1"));
        var ids = (await Commissioni()).Select(k => new KeyValuePair<string, string>("ids", k.Id.ToString())).ToList();
        await c.InviaFormMultiplo("/Commissioni", "/Commissioni/Approva", ids);

        var pagina = await (await c.GetAsync("/Commissioni")).Testo();
        Assert.Contains("Pronte ora: <strong>1</strong>", pagina); // solo quella di Mario, competenza marzo 2026
        var r = await c.InviaForm("/Commissioni", "/Commissioni/PagamentiMensili", []);
        Assert.Contains("Segnate pagate 1 commissioni (30,00 €) con riferimento AUTO-MENSILE-", await r.Testo());
        var k = await Commissioni();
        Assert.Equal(StatoCommissione.Pagata, k.Single(x => x.BeneficiarioId == rete.Mario.Id).Stato);
        Assert.Equal(StatoCommissione.DaPagare, k.Single(x => x.BeneficiarioId == rete.Luca.Id).Stato);
    }

    [Fact]
    public async Task Un_abbonamento_si_collega_a_mano_dopo_la_verifica_e_il_primo_ordine_si_registra_subito()
    {
        var c = await Admin();
        var rete = await Prepara();
        _app.Woo.Risorse["subscriptions/700"] = JsonDocument.Parse("""
            {"id":700,"parent_id":3001,"status":"active","billing_period":"month","billing_interval":"1",
             "line_items":[{"product_id":10,"variation_id":0}],"meta_data":[]}
            """).RootElement.Clone();
        _app.Woo.Risorse["orders/3001"] = JsonDocument.Parse(Ordine(3001, "processing", null)).RootElement.Clone();
        List<KeyValuePair<string, string>> Campi() =>
            [new("Abbonamento", "700"), new("PrimoOrdine", "3001"), new("Manuale", "true"), new("PrincipaleId", rete.Mario.Id.ToString()), new("Origine", "Diretto")];

        var r = await c.InviaFormMultiplo("/Abbonamenti", "/Abbonamenti", Campi());
        var testo = await r.Testo();
        Assert.Contains("Conferma il collegamento", testo);
        Assert.Contains("fatturazione ogni 1 mese", testo);
        var revisione = System.Text.RegularExpressions.Regex.Match(testo, "name=\"Revisione\" value=\"([0-9a-f]+)\"").Groups[1].Value;
        Assert.NotEmpty(revisione);
        Assert.Empty(_app.Woo.Scritture);

        List<KeyValuePair<string, string>> Conferma(string rev) => [.. Campi(), new("Revisione", rev), new("conferma", "true")];
        r = await c.InviaFormMultiplo("/Abbonamenti", "/Abbonamenti", Conferma(revisione));
        Assert.Contains("Abbonamento #700 collegato", await r.Testo());
        var (metodo, percorso, corpo) = Assert.Single(_app.Woo.Scritture);
        Assert.Equal(("PUT", "subscriptions/700"), (metodo, percorso));
        Assert.Contains("_consulens_commission_attribution", corpo);
        Assert.Contains(rete.Mario.Id.ToString(), corpo);

        var vendita = await _app.ConDb(db => db.Vendite.AsNoTracking().SingleAsync());
        Assert.Equal(rete.Mario.Id, vendita.AttribuzioneManuale!.PrincipaleId);
        Assert.Single(vendita.Periodi);
        Assert.Equal(30m, (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id).Importo);
        Assert.DoesNotContain(await Commissioni(), k => k.BeneficiarioId == rete.Luca.Id); // manuale: niente gerarchia

        // Una revisione vecchia non vale.
        r = await c.InviaFormMultiplo("/Abbonamenti", "/Abbonamenti", Conferma(new string('0', 64)));
        Assert.Contains("Il collegamento è cambiato", await r.Testo());
    }

    /// <summary>Un ordine come lo manda WooCommerce senza connettore: niente campi <c>consulens_*</c>.</summary>
    private static string OrdineNudo(long id, string creato, string? coupon, long? rinnovoDi = null) => $$"""
        {"id":{{id}},"status":"processing","currency":"EUR","total":"115.90","discount_total":"10.00",
         "date_paid_gmt":"{{creato}}","date_created_gmt":"{{creato}}",
         "billing":{"first_name":"Cliente","last_name":"Prova","email":"cliente@test.it"},
         "coupon_lines":[{{(coupon is null ? "" : $"{{\"code\":\"{coupon}\"}}")}}],
         "line_items":[{"product_id":10,"variation_id":0,"name":"Contabilità","quantity":1,"total":"90.00"}],
         "meta_data":[{{(rinnovoDi is null ? "" : $"{{\"key\":\"_subscription_renewal\",\"value\":\"{rinnovoDi}\"}}")}}]}
        """;

    /// <summary>Abbonamento mensile 700 al prodotto 10, primo ordine 600 del 15/01/2026.</summary>
    private void Abbonamento(string? primoCoupon, string meta = "")
    {
        var abbonamento = JsonDocument.Parse($$"""
            {"id":700,"parent_id":600,"status":"active","billing_period":"month","billing_interval":"1","start_date_gmt":"2026-01-15T10:00:00",
             "line_items":[{"product_id":10,"variation_id":0}],"meta_data":[{{meta}}]}
            """).RootElement.Clone();
        _app.Woo.Risorse["subscriptions/700"] = abbonamento;
        _app.Woo.Abbonamenti.Add(abbonamento);
        _app.Woo.Risorse["orders/600"] = JsonDocument.Parse(OrdineNudo(600, "2026-01-15T09:59:00", primoCoupon)).RootElement.Clone();
    }

    private Task<Vendita> VenditaDb(long ordine) => _app.ConDb(db => db.Vendite.AsNoTracking().SingleAsync(v => v.IdEsterno == ordine.ToString()));

    [Fact]
    public async Task Senza_connettore_il_portale_legge_dall_abbonamento_attribuzione_e_decorrenza_dei_rinnovi()
    {
        await Admin();
        var rete = await Prepara();
        Abbonamento("rossi10");

        // Il primo ordine, con il coupon: la decorrenza è la sua creazione, prima annualità.
        await Invia(WebhookWoo(OrdineNudo(600, "2026-01-15T09:59:00", "rossi10"), "order.created", "d-1"));
        var primo = await VenditaDb(600);
        Assert.Equal((rete.Mario.Id, false, "2026-01-15T09:59:00Z"), (primo.CollaboratoreId!.Value, primo.Ricorrente, Assert.Single(primo.Periodi).PeriodoIl));

        // Undicesimo rinnovo (15/12/2026), senza coupon: l'attribuzione viene dal coupon del primo ordine, ancora prima annualità.
        await Invia(WebhookWoo(OrdineNudo(610, "2026-12-15T10:00:20", null, rinnovoDi: 700), "order.created", "d-2"));
        var undicesimo = await VenditaDb(610);
        Assert.Equal((rete.Mario.Id, true, "2026-12-15T10:00:00Z"), (undicesimo.CollaboratoreId!.Value, undicesimo.Ricorrente, Assert.Single(undicesimo.Periodi).PeriodoIl));
        Assert.Equal("ROSSI10", Assert.Single(undicesimo.Attribuzioni).CodiceCoupon!.ToUpperInvariant());
        Assert.All(await _app.ConDb(db => db.Commissioni.AsNoTracking().Where(k => k.VenditaId == undicesimo.Id).ToListAsync()),
            k => Assert.Equal(FaseCommissione.Iniziale, k.Dettaglio!.Fase));

        // Il rinnovo dell'anniversario, creato qualche secondo dopo la scadenza: rinnovo.
        await Invia(WebhookWoo(OrdineNudo(620, "2027-01-15T10:00:20", null, rinnovoDi: 700), "order.created", "d-3"));
        var anniversario = await VenditaDb(620);
        Assert.Equal("2027-01-15T10:00:00Z", Assert.Single(anniversario.Periodi).PeriodoIl);
        Assert.All(await _app.ConDb(db => db.Commissioni.AsNoTracking().Where(k => k.VenditaId == anniversario.Id).ToListAsync()),
            k => Assert.Equal(FaseCommissione.Rinnovo, k.Dettaglio!.Fase));

        // Un ordine che il connettore ha già arricchito non costa chiamate.
        var letture = _app.Woo.Letture.Count;
        var elenchi = _app.Woo.Elenchi.Count;
        await Invia(WebhookWoo(Ordine(3001, "processing", "rossi10", ",\"consulens_commission_periods\":[],\"consulens_subscription_attributions\":[]"), "order.created", "d-4"));
        Assert.Equal((letture, elenchi), (_app.Woo.Letture.Count, _app.Woo.Elenchi.Count));
    }

    [Fact]
    public async Task Senza_connettore_il_collegamento_manuale_dell_abbonamento_vale_per_i_rinnovi()
    {
        await Admin();
        var rete = await Prepara();
        Abbonamento(null, new System.Text.Json.Nodes.JsonObject
        {
            ["key"] = "_consulens_commission_attribution",
            ["value"] = new System.Text.Json.Nodes.JsonObject
            {
                ["version"] = 2, ["firstOrderId"] = 600, ["couponCode"] = "",
                ["manualAttribution"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["primaryCollaboratorId"] = rete.Mario.Id.ToString(), ["networkCollaboratorIds"] = new System.Text.Json.Nodes.JsonArray(), ["customerOrigin"] = "direct",
                },
            },
        }.ToJsonString());

        // Il rinnovo arriva anche senza coupon (lo tiene il filtro all'ingresso) e va al collaboratore scelto a mano, senza rete.
        await Invia(WebhookWoo(OrdineNudo(610, "2026-03-15T10:00:10", null, rinnovoDi: 700), "order.created", "d-1"));
        var rinnovo = await VenditaDb(610);
        Assert.Equal(rete.Mario.Id, rinnovo.AttribuzioneManuale!.PrincipaleId);
        Assert.Equal(30m, (await Commissioni()).Single(k => k.BeneficiarioId == rete.Mario.Id).Importo);
        Assert.DoesNotContain(await Commissioni(), k => k.BeneficiarioId == rete.Luca.Id);

        // Un rinnovo di un abbonamento che non conta si elabora e non lascia nulla.
        await Invia(WebhookWoo(OrdineNudo(611, "2026-03-15T10:00:10", null, rinnovoDi: 999), "order.created", "d-2"));
        Assert.False(await _app.ConDb(db => db.Vendite.AnyAsync(v => v.IdEsterno == "611")));
        Assert.Equal(EventoWebhook.PayloadRimosso, (await _app.ConDb(db => db.EventiWebhook.SingleAsync(e => e.IdEsterno == "d-2"))).Payload);
    }

    /// <summary>Un ordine come lo registra WooCommerce dopo un clic sul link di tracciamento (attribuzione nativa degli ordini).</summary>
    private static string OrdineDaLink(long id, string slug, string? coupon = null) => $$"""
        {"id":{{id}},"status":"processing","currency":"EUR","total":"115.90","discount_total":"0.00",
         "date_paid_gmt":"2026-03-15T09:00:00","date_created_gmt":"2026-03-15T08:59:00",
         "billing":{"first_name":"Cliente","last_name":"Prova","email":"cliente@test.it"},
         "coupon_lines":[{{(coupon is null ? "" : $"{{\"code\":\"{coupon}\"}}")}}],
         "line_items":[{"product_id":10,"variation_id":0,"name":"Contabilità","quantity":1,"total":"90.00"}],
         "meta_data":[{"key":"_wc_order_attribution_source_type","value":"utm"},{"key":"_wc_order_attribution_utm_source","value":"consulens-partner"},
                      {"key":"_wc_order_attribution_utm_medium","value":"link"},{"key":"_wc_order_attribution_utm_campaign","value":"{{slug}}"}]}
        """;

    private Task<Collaboratore> ConSlug(Collaboratore c, string slug) => _app.ConDb(async db =>
    {
        var x = await db.Collaboratori.SingleAsync(k => k.Id == c.Id);
        x.Aggiorna(x.Nome, x.Email, x.Tipo, x.Sezioni, slug, DateTime.UtcNow);
        await db.SaveChangesAsync();
        return x;
    });

    [Fact]
    public async Task Il_link_di_tracciamento_conta_i_clic_e_porta_al_negozio_con_i_parametri_del_collaboratore()
    {
        var rete = await Prepara();
        await ConSlug(rete.Mario, "mario-rossi");
        var c = _app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        async Task<string> Vai(string percorso)
        {
            var r = await c.GetAsync(percorso);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            return r.Headers.Location!.ToString();
        }
        Assert.Equal("https://negozio.test/?utm_source=consulens-partner&utm_medium=link&utm_campaign=mario-rossi&utm_content=home", await Vai("/l/mario-rossi"));
        Assert.Equal("https://negozio.test/prezzi/?utm_source=consulens-partner&utm_medium=link&utm_campaign=mario-rossi&utm_content=prezzi", await Vai("/l/Mario-Rossi/prezzi"));
        Assert.StartsWith("https://negozio.test/?utm_source", await Vai("/l/mario-rossi/sconosciuta")); // destinazione sconosciuta: la home
        Assert.Equal("https://negozio.test/", await Vai("/l/nessuno"));                                   // slug sconosciuto: nessun parametro

        var clic = await _app.ConDb(db => db.ClicLink.AsNoTracking().OrderBy(x => x.Destinazione).Select(x => new { x.Destinazione, x.Clic }).ToListAsync());
        Assert.Equal([("home", 2), ("prezzi", 1)], clic.Select(x => (x.Destinazione, x.Clic)));
    }

    [Fact]
    public async Task Un_ordine_arrivato_dal_link_senza_coupon_vale_come_il_coupon_del_collaboratore()
    {
        var admin = await Admin();
        var rete = await Prepara();
        await ConSlug(rete.Mario, "mario-rossi");

        // Il filtro all'ingresso lo tiene; va a Mario con ROSSI10, con la sua retrocessione diretta e quella di rete di Luca.
        await Invia(WebhookWoo(OrdineDaLink(3101, "mario-rossi"), "order.created", "d-1"));
        var vendita = await _app.ConDb(db => db.Vendite.AsNoTracking().SingleAsync());
        Assert.Equal((rete.Mario.Id, rete.Coupon.Id, true), (vendita.CollaboratoreId!.Value, vendita.CouponId!.Value, vendita.ViaLink));
        var k = await Commissioni();
        Assert.Equal([(rete.Mario.Id, 30m), (rete.Luca.Id, 8m)], k.Select(x => (x.BeneficiarioId, x.Importo)));
        Assert.Contains("dal link di tracciamento", await (await admin.GetAsync($"/Vendite/Dettaglio/{vendita.Id}")).Testo());

        // Il collaboratore vede i suoi link e l'ordine arrivato dal link.
        var portale = await (await admin.GetAsync($"/Portale?collaboratore={rete.Mario.Id}")).Testo();
        Assert.Contains("http://localhost/l/mario-rossi/prezzi", portale);
        Assert.Contains("1 ordini dal link", portale);

        // Con un coupon nell'ordine vince il coupon: niente "dal link".
        await Invia(WebhookWoo(OrdineDaLink(3102, "mario-rossi", coupon: "rossi10"), "order.created", "d-2"));
        Assert.False((await VenditaDb(3102)).ViaLink);
    }

    [Fact]
    public async Task Se_il_coupon_del_link_non_si_puo_decidere_l_evento_resta_in_errore_finche_lo_staff_lo_sceglie()
    {
        var admin = await Admin();
        var rete = await Prepara();
        await ConSlug(rete.Mario, "mario-rossi");
        var secondo = await _app.ConDb(async db =>
        {
            var x = new Coupon(CouponTests.Dati(codice: "ROSSI20"), await db.Collaboratori.SingleAsync(c => c.Id == rete.Mario.Id), DateTime.UtcNow);
            db.Coupon.Add(x);
            await db.SaveChangesAsync();
            return x;
        });

        await Invia(WebhookWoo(OrdineDaLink(3201, "mario-rossi"), "order.created", "d-1"));
        var evento = await _app.ConDb(db => db.EventiWebhook.AsNoTracking().SingleAsync());
        Assert.Equal(StatoEvento.Errore, evento.Stato);
        Assert.Contains("ha più coupon per i clienti", evento.UltimoErrore);

        // Lo staff sceglie ROSSI20 come coupon del link e riprova l'evento.
        var scheda = $"/Collaboratori/Modifica/{rete.Mario.Id}";
        Assert.Contains("Coupon del link", await (await admin.GetAsync(scheda)).Testo());
        await admin.InviaForm(scheda, $"/Collaboratori/CouponLink/{rete.Mario.Id}", new() { ["couponId"] = secondo.Id.ToString() });
        await admin.InviaForm("/Integrazioni", $"/Integrazioni/Riprova/{evento.Id}", []);
        await _app.ConDb(async db =>
        {
            await _app.Services.GetRequiredService<ElaborazioneWebhook>().ElaboraAsync(evento.Id, CancellationToken.None);
            return 0;
        });
        Assert.Equal((secondo.Id, true), ((await VenditaDb(3201)).CouponId!.Value, (await VenditaDb(3201)).ViaLink));
    }

    [Fact]
    public async Task Vendite_e_commissioni_richiedono_i_loro_permessi()
    {
        var email = $"staff{Guid.NewGuid():N}@test.it";
        await _app.CreaStaff(email, PermessoStaff.Vendite);
        var c = _app.CreateClient();
        await c.Accedi(email);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/Vendite")).StatusCode);
        foreach (var pagina in new[] { "/Commissioni", "/Abbonamenti", "/Commissioni/Nuova" })
            Assert.Contains("/Account/AccessoNegato", (await c.GetAsync(pagina)).RequestMessage!.RequestUri!.PathAndQuery);
    }
}
