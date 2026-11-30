using System.Net;
using CP.Domain.Accessi;
using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Tests.Domain;
using Microsoft.EntityFrameworkCore;

namespace CP.Tests.Web;

/// <summary>
/// Il portale del partner: vede solo le commissioni approvate o pagate (mai in attesa né sospese, A2), il cliente solo per
/// le sue vendite, le sezioni controllate sul server (A9); il super amministratore lo guarda in anteprima.
/// </summary>
public sealed class PortaleWebTests : IDisposable
{
    private static readonly DateTime Adesso = DateTime.UtcNow;
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    private sealed record Dati(Collaboratore Mario, Collaboratore Luca, Coupon CouponMario, Coupon CouponLead, RegolaEconomica Regola, Contratto Contratto);

    /// <summary>
    /// Luca è superiore di Mario. Mario ha un coupon clienti, uno di segnalazione e queste commissioni: 30 € approvata e 20 €
    /// pagata (vendite sue), 99 € in attesa, 77 € approvata ma sospesa, 8 € di rete da una vendita del subordinato Anna.
    /// </summary>
    private Task<Dati> Prepara(IEnumerable<SezionePortale>? sezioni = null) => _app.ConDb(async db =>
    {
        var luca = new Collaboratore("Luca Bianchi", "luca@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, Adesso);
        var mario = new Collaboratore("Mario Rossi", "mario@test.it", TipoCollaboratore.Partner, sezioni ?? Enum.GetValues<SezionePortale>(), "mario-rossi", Adesso);
        var anna = new Collaboratore("Anna Verdi", "anna@test.it", TipoCollaboratore.Affiliato, Collaboratore.SezioniPredefinite, null, Adesso);
        var superiori = new Dictionary<Guid, Guid?> { [luca.Id] = null, [mario.Id] = null, [anna.Id] = null };
        mario.ImpostaSuperiore(luca.Id, superiori, Adesso);
        anna.ImpostaSuperiore(mario.Id, superiori, Adesso);
        var regola = new RegolaEconomica(new DatiRegola("Partner", TipoCalcolo.PerProdotto, null, true, null,
            [new RigaProdotto(10, null, "Tenuta contabile", "Plus", ModoValore.Fisso, Fatturazione.Manuale, [], new ImportiRiga(30, 40, 25, 35, 5, 7, 5, 7))],
            false, true), Adesso);
        var contratto = new Contratto(mario.Id, new DatiContratto("C-MARIO", "Partnership", StatoContratto.FirmatoAttivo, regola.Id,
            Adesso.AddMonths(-6), null, true, false, null, ModalitaRinnovo.Manuale, 0, "Clausola di prova"), Adesso);
        contratto.ImpostaFileFirmato("contratti/finto.pdf", Adesso);
        var coupon = new Coupon(CouponTests.Dati(codice: "MROSSI10"), mario, Adesso);
        var lead = new Coupon(CouponTests.Dati(codice: "SEGNALAZIONEMROSSI", tipo: TipoCoupon.Segnalazione), mario, Adesso);
        var annaCoupon = new Coupon(CouponTests.Dati(codice: "AVERDI5"), anna, Adesso);
        db.AddRange(luca, mario, anna, regola, contratto, coupon, lead, annaCoupon);

        Vendita V(string id, Collaboratore c, Coupon k, string cliente) => new(new DatiVendita(Piattaforma.WooCommerce, id, c.Id, k.Id, $"{cliente.ToLowerInvariant()}@clienti.it",
            cliente, 100, 100, 90, "EUR", "completed", false, Adesso.AddDays(-10), Adesso.AddDays(-10), [new RigaVendita(10, 0, "Tenuta contabile", 1, 90)], [], [], null), Adesso);
        var v1 = V("1001", mario, coupon, "Giulia");
        var v2 = V("1002", mario, coupon, "Paolo");
        var v3 = V("1003", mario, coupon, "Sara");
        var v4 = V("1004", mario, coupon, "Nascosto");
        var v5 = V("2001", anna, annaCoupon, "Cliente di Anna");
        db.Vendite.AddRange(v1, v2, v3, v4, v5);
        var dettaglio = new DettaglioCalcolo("Partner", TipoCalcolo.PerProdotto, FaseCommissione.Iniziale, OrigineCliente.Diretto, null, []);
        Commissione K(Vendita v, decimal importo, TipoCommissione tipo = TipoCommissione.Diretta) =>
            Commissione.Calcolata(v.Id, mario.Id, regola.Id, importo, "EUR", tipo, null, tipo == TipoCommissione.Rete ? dettaglio with { CollaboratoreOrigineId = anna.Id } : dettaglio, Adesso);
        var approvata = K(v1, 30); approvata.Approva(Adesso);
        var pagata = K(v2, 20); pagata.Approva(Adesso); pagata.SegnaPagata(Adesso, "BONIFICO-1", null, Adesso);
        var inAttesa = K(v3, 99);
        var sospesa = K(v4, 77); sospesa.Approva(Adesso); sospesa.Sospendi(Adesso);
        var rete = K(v5, 8, TipoCommissione.Rete); rete.Approva(Adesso);
        db.Commissioni.AddRange(approvata, pagata, inAttesa, sospesa, rete);
        await db.SaveChangesAsync();
        return new Dati(mario, luca, coupon, lead, regola, contratto);
    });

    private async Task<HttpClient> Partner(Collaboratore c)
    {
        await _app.CreaPartner(c.Email, c.Id);
        var client = _app.CreateClient();
        await client.Accedi(c.Email);
        return client;
    }

    [Fact]
    public async Task Il_partner_vede_solo_commissioni_approvate_o_pagate_e_il_cliente_solo_delle_sue_vendite()
    {
        var d = await Prepara();
        var c = await Partner(d.Mario);
        var r = await c.GetAsync("/");
        var pagina = await r.Testo();
        Assert.EndsWith("/Portale", r.RequestMessage!.RequestUri!.AbsolutePath);
        Assert.Contains("Buongiorno, Mario Rossi", pagina);
        Assert.Contains("MROSSI10", pagina);
        Assert.Contains("http://localhost/l/mario-rossi", pagina); // link di tracciamento del portale (non più consulens.online/go/)
        Assert.Contains("50,00 €", pagina); // totale di competenza: 30 approvata + 20 pagata
        Assert.Contains("Giulia", pagina);
        Assert.Contains("Paolo", pagina);
        Assert.DoesNotContain("99,00", pagina); // in attesa
        Assert.DoesNotContain("77,00", pagina); // sospesa (A2)
        Assert.DoesNotContain("Nascosto", pagina);
        Assert.DoesNotContain("8,00 €", pagina); // la rete sta nella sua sezione

        var rete = await (await c.GetAsync("/Portale/Rete")).Testo();
        Assert.Contains("Anna Verdi", rete);
        Assert.Contains("AVERDI5", rete);
        Assert.Contains("8,00 €", rete);
        Assert.DoesNotContain("Cliente di Anna", rete); // il cliente della rete non si vede
        Assert.DoesNotContain("Luca Bianchi", rete); // il superiore non è nella rete
    }

    [Fact]
    public async Task Le_sezioni_non_abilitate_non_si_aprono_neanche_dall_indirizzo()
    {
        var d = await Prepara([SezionePortale.Lead, SezionePortale.Materiali]);
        var c = await Partner(d.Mario);
        var r = await c.GetAsync("/Portale");
        Assert.EndsWith("/Portale/Lead", r.RequestMessage!.RequestUri!.AbsolutePath); // senza cruscotto, la prima sezione abilitata
        var menu = await r.Testo();
        Assert.DoesNotContain("href=\"/Portale/Rete\"", menu);
        foreach (var pagina in new[] { "/Portale/Rete", "/Portale/Listino", "/Portale/Contratto" })
            Assert.Contains("/Account/AccessoNegato", (await c.GetAsync(pagina)).RequestMessage!.RequestUri!.PathAndQuery);
        Assert.Contains("/Account/AccessoNegato", (await c.GetAsync($"/Documenti/Contratto/{d.Contratto.Id}")).RequestMessage!.RequestUri!.PathAndQuery);
        // Un partner non può aprire il portale di un altro.
        Assert.Contains("/Account/AccessoNegato", (await c.GetAsync($"/Portale/Lead?collaboratore={d.Luca.Id}")).RequestMessage!.RequestUri!.PathAndQuery);
    }

    [Fact]
    public async Task Il_lead_inviato_dal_portale_usa_il_coupon_di_segnalazione_e_non_mostra_le_note_interne()
    {
        var d = await Prepara();
        var c = await Partner(d.Mario);
        var modulo = await (await c.GetAsync("/Portale/Lead")).Testo();
        Assert.Contains("Tenuta contabile · Plus", modulo); // servizi dalla regola del contratto
        Assert.Contains("Altro / da definire", modulo);

        var r = await c.InviaForm("/Portale/Lead", "/Portale/Lead", new()
        {
            ["Nome"] = "Elena", ["Cognome"] = "Galli", ["Email"] = "elena@galli.it", ["Servizio"] = "Tenuta contabile · Plus", ["Consenso"] = "true",
        });
        Assert.Contains("Segnalazione ricevuta", await r.Testo());
        var s = await _app.ConDb(db => db.Segnalazioni.SingleAsync());
        Assert.Equal((d.Mario.Id, d.CouponLead.Id), (s.CollaboratoreId, s.CouponId!.Value));
        await _app.ConDb(async db =>
        {
            var x = await db.Segnalazioni.SingleAsync();
            x.AggiornaAvanzamento(StatoLead.Contattata, "Nota riservata dello staff", DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });
        var storico = await (await c.GetAsync("/Portale/Lead")).Testo();
        Assert.Contains("Elena Galli", storico);
        Assert.Contains("Contattata", storico);
        Assert.DoesNotContain("Nota riservata", storico);

        r = await c.InviaForm("/Portale/Lead", "/Portale/Lead", new() { ["Nome"] = "X", ["Cognome"] = "Y", ["Email"] = "x@y.it", ["Servizio"] = "Altro / da definire" });
        Assert.Contains("Conferma di essere autorizzato", await r.Testo());
    }

    [Fact]
    public async Task Il_listino_applica_lo_sconto_del_coupon_clienti_solo_ai_prodotti_ammessi()
    {
        var d = await Prepara();
        var servizio = ServiziCatalogo.Noti.First();
        _app.Catalogo.Voci.AddRange([
            new VoceCatalogo("product:10", 10, null, "Tenuta contabile", "", "Tenuta contabile", "200.00", false, [], servizio, "https://negozio.test/p/10", "TC-10"),
            new VoceCatalogo("product:11", 11, null, "Apertura P.IVA", "", "Apertura P.IVA", "100.00", false, [], servizio),
        ]);
        await _app.ConDb(async db =>
        {
            var k = await db.Coupon.SingleAsync(x => x.Id == d.CouponMario.Id);
            var mario = await db.Collaboratori.SingleAsync(x => x.Id == d.Mario.Id);
            k.Aggiorna(CouponTests.Dati(codice: "MROSSI10", sconto: 10) with { ProdottiEsclusi = [11] }, mario, DateTime.UtcNow);
            return await db.SaveChangesAsync();
        });
        var c = await Partner(d.Mario);
        var pagina = await (await c.GetAsync("/Portale/Listino")).Testo();
        Assert.Contains("MROSSI10", pagina);
        Assert.DoesNotContain("SEGNALAZIONEMROSSI", pagina); // i coupon di segnalazione non servono al listino
        Assert.Contains("180,00 €", pagina); // 200 − 10 %
        Assert.Contains("Coupon non applicabile", pagina); // l'apertura è esclusa
        Assert.Contains("https://negozio.test/p/10", pagina);
    }

    [Fact]
    public async Task Materiali_e_contratto_si_vedono_solo_se_sono_del_partner()
    {
        var d = await Prepara();
        await _app.ConDb(async db =>
        {
            db.Materiali.Add(new Materiale(new DatiMateriale("Presentazione partner", "Vendita", "1.0", null, VisibilitaMateriale.Partner, [], true), null, "https://consulens.online/kit", DateTime.UtcNow));
            db.Materiali.Add(new Materiale(new DatiMateriale("Solo influencer", "Social", null, null, VisibilitaMateriale.Influencer, [], true), null, "https://consulens.online/social", DateTime.UtcNow));
            db.Materiali.Add(new Materiale(new DatiMateriale("Per Luca", "Vendita", null, null, VisibilitaMateriale.Selezionati, [d.Luca.Id], true), null, "https://consulens.online/luca", DateTime.UtcNow));
            return await db.SaveChangesAsync();
        });
        var c = await Partner(d.Mario);
        var materiali = await (await c.GetAsync("/Portale/Materiali")).Testo();
        Assert.Contains("Presentazione partner", materiali);
        Assert.DoesNotContain("Solo influencer", materiali);
        Assert.DoesNotContain("Per Luca", materiali);

        var contratto = await (await c.GetAsync("/Portale/Contratto")).Testo();
        Assert.Contains("C-MARIO", contratto);
        Assert.Contains("Clausola di prova", contratto);
        Assert.Contains("Cliente diretto: <strong>30,00 €</strong>", contratto);
        Assert.Contains("Lead della rete: <strong>7,00 €</strong>", contratto);
        Assert.Contains("Rinnovo", contratto);
    }

    [Fact]
    public async Task Il_super_amministratore_vede_il_portale_in_anteprima_e_lo_staff_no()
    {
        var d = await Prepara();
        var email = $"admin{Guid.NewGuid():N}@test.it";
        await _app.CreaAmministratore(email);
        var admin = _app.CreateClient();
        await admin.Accedi(email);
        var scheda = await (await admin.GetAsync($"/Collaboratori/Modifica/{d.Mario.Id}")).Testo();
        Assert.Contains($"/Portale?collaboratore={d.Mario.Id}", scheda);
        var anteprima = await (await admin.GetAsync($"/Portale?collaboratore={d.Mario.Id}")).Testo();
        Assert.Contains("Anteprima del portale di Mario Rossi", anteprima);
        Assert.Contains("50,00 €", anteprima);
        Assert.Contains($"/Portale/Rete?collaboratore={d.Mario.Id}", anteprima);

        var staffEmail = $"staff{Guid.NewGuid():N}@test.it";
        await _app.CreaStaff(staffEmail, Enum.GetValues<PermessoStaff>());
        var staff = _app.CreateClient();
        await staff.Accedi(staffEmail);
        Assert.Contains("/Account/AccessoNegato", (await staff.GetAsync($"/Portale?collaboratore={d.Mario.Id}")).RequestMessage!.RequestUri!.PathAndQuery);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/")).StatusCode); // lo staff resta nella sua panoramica
    }
}
