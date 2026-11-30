using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CP.Domain.Accessi;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Web.Infrastruttura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Campagne Revolut con il protocollo del plugin attuale: lotti, sincronizzazione, coda delle modifiche, consegne, utilizzi.</summary>
public sealed partial class CampagneWebTests : IDisposable
{
    private readonly AppFactory _app = new();

    public CampagneWebTests()
    {
        _app.Woo.Risorse["consulens-campaigns/capabilities"] = Json("""{"planCodes":true,"customerLinks":true,"maxBatchSize":500}""");
        _app.Woo.Risposte["consulens-campaigns/batches"] = Json("""{"ok":true,"planAware":true}""");
        _app.Woo.Risposte["consulens-campaigns/manage"] = Json("""{"ok":true}""");
    }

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

    private Task<Collaboratore> Revolut() => _app.ConDb(async db =>
    {
        var c = new Collaboratore("Revolut Ltd", "partner@revolut.test", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, DateTime.UtcNow);
        db.Collaboratori.Add(c);
        await db.SaveChangesAsync();
        return c;
    });

    private async Task<Guid> Campagna(HttpClient c)
    {
        var revolut = await Revolut();
        var r = await c.InviaFormMultiplo("/Campagne/Nuova", "/Campagne/Nuova", [new("PartnerId", revolut.Id.ToString()), new("Nome", "Revolut Pro"),
            new("Forfettario", "43109"), new("Semplificato", "43110"), new("Ordinario", "43111"), new("Apertura", "43112"), new("Annuali", "6641, 34129, 35143")]);
        Assert.Contains("Campagna Revolut Pro creata.", await r.Testo());
        return await _app.ConDb(db => db.Campagne.Select(x => x.Id).SingleAsync());
    }

    private async Task<Guid> Lotto(HttpClient c, Guid campagna, int quantita = 10, string piano = "Standard")
    {
        await c.InviaFormMultiplo($"/Campagne/Dettaglio/{campagna}", "/Campagne/NuovoLotto", [new("id", campagna.ToString()), new("piano", piano), new("quantita", quantita.ToString())]);
        return await _app.ConDb(db => db.LottiCodici.OrderByDescending(l => l.CreatoIl).Select(l => l.Id).FirstAsync());
    }

    [GeneratedRegex("REV-[SLPMU][A-HJ-NP-Z2-9]{6}")]
    private static partial Regex Codice();

    [Fact]
    public async Task Un_lotto_si_genera_si_scarica_e_a_WooCommerce_vanno_solo_le_impronte()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var lotto = await Lotto(c, campagna);

        var csv = await (await c.GetAsync($"/Campagne/ScaricaLotto?lottoId={lotto}")).Content.ReadAsStringAsync();
        var codici = Codice().Matches(csv).Select(m => m.Value).ToList();
        Assert.Equal(10, codici.Distinct().Count());
        Assert.StartsWith("﻿\"codice\"", csv);
        // Il testo è cifrato nel database e non finisce nel registro.
        var salvati = await _app.ConDb(db => db.CodiciCampagna.AsNoTracking().ToListAsync());
        Assert.All(salvati, k => Assert.DoesNotContain(k.CodiceProtetto!, codici));
        var registro = string.Join("\n", await _app.ConDb(db => db.Registro.Select(v => v.Dopo ?? "").ToListAsync()));
        Assert.DoesNotContain(codici[0], registro);

        var r = await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        Assert.Contains("Lotto sincronizzato con WooCommerce.", await r.Testo());
        var (_, percorso, corpo) = _app.Woo.Scritture.Single(s => s.Percorso == "consulens-campaigns/batches");
        Assert.Contains("\"revolutPlan\":\"standard\"", corpo);
        Assert.Contains(CP.Domain.Campagne.CodiciCampagna.Impronta(codici[0]), corpo);
        Assert.DoesNotContain(codici[0], corpo);
        Assert.Equal(StatoSincronizzazioneLotto.Sincronizzato, (await _app.ConDb(db => db.LottiCodici.SingleAsync())).Sincronizzazione);
    }

    [Fact]
    public async Task Un_plugin_vecchio_blocca_la_sincronizzazione_dei_codici_per_piano()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var lotto = await Lotto(c, campagna);
        _app.Woo.Risposte["consulens-campaigns/batches"] = Json("""{"ok":true}""");
        var r = await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        Assert.Contains("Aggiorna Consulens Partner Campaigns alla versione 0.6.0", await r.Testo());
        Assert.Equal(StatoSincronizzazioneLotto.Errore, (await _app.ConDb(db => db.LottiCodici.SingleAsync())).Sincronizzazione);
    }

    [Fact]
    public async Task Una_modifica_vale_solo_dopo_la_conferma_di_WooCommerce_e_blocca_le_altre_finche_e_in_sospeso()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var lotto = await Lotto(c, campagna);
        var dettaglio = $"/Campagne/Dettaglio/{campagna}";

        _app.Woo.ErroriScrittura["consulens-campaigns/manage"] = (HttpStatusCode.ServiceUnavailable, "");
        var r = await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Disattiva", ["ritorno"] = dettaglio });
        Assert.Contains("Modifica in sospeso", await r.Testo());
        Assert.True((await _app.ConDb(db => db.LottiCodici.SingleAsync())).Attivo);
        var pagina = await r.Testo();
        Assert.Contains("Riprova sincronizzazione", pagina);

        // Un'altra modifica non passa finché quella in sospeso non è confermata.
        r = await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Campagna", ["id"] = campagna.ToString(), ["azione"] = "Disattiva", ["ritorno"] = dettaglio });
        Assert.Contains("Completa prima la sincronizzazione della modifica in sospeso.", await r.Testo());

        _app.Woo.ErroriScrittura.Clear();
        var operazione = await _app.ConDb(db => db.OperazioniCampagna.SingleAsync(o => o.Stato == StatoOperazione.InAttesa));
        r = await c.InviaForm(dettaglio, "/Campagne/Riprova", new() { ["operazioneId"] = operazione.Id.ToString(), ["ritorno"] = dettaglio });
        Assert.Contains("Modifica confermata da WooCommerce.", await r.Testo());
        var dopo = await _app.ConDb(db => db.LottiCodici.SingleAsync());
        Assert.Equal((false, 1), (dopo.Attivo, dopo.Revisione));
        var invii = _app.Woo.Scritture.Where(s => s.Percorso == "consulens-campaigns/manage").ToList();
        Assert.Equal(2, invii.Count);
        Assert.Contains(operazione.Id.ToString(), invii[1].Corpo); // stessa operazione: WooCommerce non la applica due volte
        Assert.Contains("\"isActive\":false", invii[1].Corpo);
        Assert.Contains("\"revision\":1", invii[1].Corpo);

        // Un rifiuto definitivo chiude l'operazione senza bloccare le successive.
        _app.Woo.ErroriScrittura["consulens-campaigns/manage"] = (HttpStatusCode.Conflict, """{"code":"stale","message":"Revisione superata."}""");
        r = await c.InviaForm(dettaglio, "/Campagne/Stato", new() { ["ambito"] = "Lotto", ["id"] = lotto.ToString(), ["azione"] = "Attiva", ["ritorno"] = dettaglio });
        Assert.Contains("Revisione superata.", await r.Testo());
        Assert.False(await _app.ConDb(db => db.OperazioniCampagna.AnyAsync(o => o.Stato == StatoOperazione.InAttesa)));
    }

    private static string Utilizzo(Guid id, int ordine = 0, string extra = "") => $$"""
        {"id":"{{id}}","revoked":false,"trialOrderId":{{ordine}},"customerId":{{(ordine > 0 ? 77 : 0)}},
         "customerName":"{{(ordine > 0 ? "Giulia Neri" : "")}}","customerFirstName":"{{(ordine > 0 ? "Giulia" : "")}}","customerLastName":"{{(ordine > 0 ? "Neri" : "")}}",
         "customerEmail":"{{(ordine > 0 ? "giulia@test.it" : "")}}","trialRegime":{{(ordine > 0 ? "\"forfettario\"" : "null")}},"trialPaid":{{(ordine > 0 ? "true" : "false")}},
         "trialStart":{{(ordine > 0 ? "\"2026-11-02 09:00:00\"" : "null")}},"trialEnd":{{(ordine > 0 ? "\"2027-05-02 09:00:00\"" : "null")}},
         "trialOrderStatus":{{(ordine > 0 ? "\"completed\"" : "null")}},"creditGrantedCents":{{(ordine > 0 ? 5000 : 0)}},"creditUsedCents":{{(ordine > 0 ? 1200 : 0)}},
         "creditReservedCents":0,"creditRemainingCents":{{(ordine > 0 ? 3800 : 0)}},"creditAvailableCents":{{(ordine > 0 ? 3800 : 0)}}{{extra}}}
        """;

    [Fact]
    public async Task Gli_utilizzi_letti_da_WooCommerce_alimentano_prove_ed_esportazione_senza_crediti_ne_beneficio()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var lotto = await Lotto(c, campagna, 3);
        await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/Sincronizza", new() { ["lottoId"] = lotto.ToString() });
        var ids = await _app.ConDb(db => db.CodiciCampagna.OrderBy(k => k.Id).Select(k => k.Id).ToListAsync());
        _app.Woo.Risorse[$"consulens-campaigns/batches/{lotto}"] = Json($"{{\"codes\":[{Utilizzo(ids[0], 501)},{Utilizzo(ids[1])},{Utilizzo(ids[2])}]}}");

        var r = await c.InviaForm($"/Campagne/Dettaglio/{campagna}", "/Campagne/AggiornaUtilizzi", new() { ["lottoId"] = lotto.ToString() });
        Assert.Contains("Utilizzi aggiornati per 3 codici.", await r.Testo());

        var usati = await (await c.GetAsync($"/Campagne/Codici/{campagna}?uso=usati")).Testo();
        Assert.Contains("Giulia Neri", usati);
        Assert.Contains("Prova attivata", usati);
        Assert.Contains("#501", usati);
        Assert.DoesNotContain("Non assegnato", usati);

        var csv = await (await c.GetAsync($"/Campagne/EsportaAcquisti/{campagna}")).Content.ReadAsStringAsync();
        var righe = csv.TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, righe.Length);
        Assert.StartsWith("\"Giulia\",\"Neri\",\"giulia@test.it\",\"Flat-rate tax regime (Forfettario)\",\"REV-S", righe[1]);
        Assert.EndsWith("\"2026-11-02 09:00:00\",\"2027-05-02 09:00:00\"", righe[1]);

        // Con l'accordo attuale ogni codice dà solo la prova: niente crediti né scelta del beneficio (decisione 7).
        Assert.DoesNotContain("Credito", usati);
        Assert.DoesNotContain("38,00", usati);
        Assert.Equal(HttpStatusCode.NotFound, (await c.GetAsync("/Campagne/Crediti")).StatusCode);
        Assert.DoesNotContain("Crediti Revolut", await (await c.GetAsync("/Campagne")).Testo());
        Assert.DoesNotContain("Beneficio", await (await c.GetAsync($"/Campagne/Modifica?ambito=Lotto&id={lotto}")).Testo());
    }

    [Fact]
    public async Task Una_consegna_grande_si_genera_e_sincronizza_a_blocchi_e_si_esporta_per_piano()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var id = Guid.NewGuid();
        var campi = new List<KeyValuePair<string, string>> { new("id", campagna.ToString()), new("consegnaId", id.ToString()), new("nome", "Dicembre"),
            new("standard", "600"), new("plus", "0"), new("premium", "10"), new("metal", "0"), new("ultra", "0") };
        var r = await c.InviaFormMultiplo($"/Campagne/Dettaglio/{campagna}", "/Campagne/NuovaConsegna", campi.ToList());
        Assert.Contains("Consegna di 610 codici creata", await r.Testo());
        // Lo stesso invio ripetuto non crea un doppione.
        await c.InviaFormMultiplo($"/Campagne/Dettaglio/{campagna}", "/Campagne/NuovaConsegna", campi.ToList());
        Assert.Equal(1, await _app.ConDb(db => db.ConsegneCodici.CountAsync()));

        var token = await c.TokenDa($"/Campagne/Dettaglio/{campagna}");
        for (var passo = 0; passo < 10; passo++)
        {
            var risposta = await c.PostAsync("/Campagne/Avanza", new FormUrlEncodedContent(new Dictionary<string, string> { ["consegnaId"] = id.ToString(), ["__RequestVerificationToken"] = token }));
            var esito = JsonDocument.Parse(await risposta.Content.ReadAsStringAsync()).RootElement;
            Assert.Equal(HttpStatusCode.OK, risposta.StatusCode);
            if (esito.GetProperty("fatta").GetBoolean()) break;
        }
        var lotti = await _app.ConDb(db => db.LottiCodici.AsNoTracking().OrderBy(l => l.CreatoIl).ToListAsync());
        Assert.Equal([500, 100, 10], lotti.Select(l => l.Quantita));
        Assert.All(lotti, l => Assert.Equal(StatoSincronizzazioneLotto.Sincronizzato, l.Sincronizzazione));
        Assert.Equal("Dicembre · Standard · 501–600", lotti[1].Nome);

        var csv = await (await c.GetAsync($"/Campagne/ScaricaConsegna?consegnaId={id}")).Content.ReadAsStringAsync();
        var righe = csv.TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(611, righe.Length);
        Assert.Equal("\"Revolut plan\",\"Revolut code\"", righe[0]);
        Assert.All(righe.Skip(1).Take(600), x => Assert.StartsWith("\"Standard\",\"REV-S", x));
        Assert.All(righe.Skip(601), x => Assert.StartsWith("\"Premium\",\"REV-P", x));
    }

    [Fact]
    public async Task I_vecchi_codici_senza_testo_si_recuperano_solo_con_il_CSV_del_loro_lotto()
    {
        var c = await Admin();
        var campagna = await Campagna(c);
        var lotto = await Lotto(c, campagna, 2);
        var csvOriginale = await (await c.GetAsync($"/Campagne/ScaricaLotto?lottoId={lotto}")).Content.ReadAsStringAsync();
        // Come un codice importato dal vecchio portale: solo l'impronta.
        await _app.ConDb(async db =>
        {
            await db.Database.ExecuteSqlRawAsync("UPDATE CodiciCampagna SET CodiceProtetto = NULL");
            return 0;
        });
        var r = await c.GetAsync($"/Campagne/ScaricaLotto?lottoId={lotto}");
        Assert.Contains("recupera prima il CSV originale", await r.Testo());

        var estraneo = "\"codice\"\r\n\"REV-SABCDEF\"\r\n";
        r = await c.InviaFormConFile($"/Campagne/Dettaglio/{campagna}", "/Campagne/Recupera", [new("lottoId", lotto.ToString())], "csv", "lotto.csv", Encoding.UTF8.GetBytes(estraneo));
        Assert.Contains("non appartengono al lotto", await r.Testo());

        r = await c.InviaFormConFile($"/Campagne/Dettaglio/{campagna}", "/Campagne/Recupera", [new("lottoId", lotto.ToString())], "csv", "lotto.csv", Encoding.UTF8.GetBytes(csvOriginale));
        Assert.Contains("Recuperati 2 codici.", await r.Testo());
        Assert.Equal(csvOriginale, await (await c.GetAsync($"/Campagne/ScaricaLotto?lottoId={lotto}")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Le_campagne_richiedono_il_permesso_coupon()
    {
        var email = $"staff{Guid.NewGuid():N}@test.it";
        await _app.CreaStaff(email, PermessoStaff.Commissioni);
        var c = _app.CreateClient();
        await c.Accedi(email);
        foreach (var pagina in new[] { "/Campagne", "/Campagne/Nuova" })
            Assert.Contains("/Account/AccessoNegato", (await c.GetAsync(pagina)).RequestMessage!.RequestUri!.PathAndQuery);
    }
}
