using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Coupons;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Analisi;
using CP.Infrastructure.WooCommerce;
using CP.Tests.Domain;
using CP.Web.Infrastruttura;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CP.Tests.Infrastructure;

/// <summary>Client di WooCommerce e OpenAI con risposte finte, lettura dei coupon e corpo inviato a WooCommerce.</summary>
public sealed class IntegrazioniClientTests
{
    private sealed class Risposte(Func<HttpRequestMessage, int, HttpResponseMessage> rispondi) : HttpMessageHandler
    {
        public List<HttpRequestMessage> Richieste { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            Richieste.Add(r);
            return Task.FromResult(rispondi(r, Richieste.Count));
        }
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode stato = HttpStatusCode.OK) =>
        new(stato) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static ClienteWooCommerce Woo(Risposte h, string url = "https://negozio.test") =>
        new(new HttpClient(h), Options.Create(new OpzioniWooCommerce { Url = url, ChiaveConsumatore = "ck_1", SegretoConsumatore = "cs_1" }), new LimitatoreWooCommerce());

    [Theory]
    [InlineData("https://negozio.example.com", true)]
    [InlineData("http://negozio.example.com", false)]
    [InlineData("http://127.0.0.1:9400", true)]
    [InlineData("http://localhost:9400", true)]
    [InlineData("http://192.168.1.10", false)]
    public void WooCommerce_vuole_HTTPS_tranne_sul_computer_stesso(string url, bool configurato) =>
        Assert.Equal(configurato, new OpzioniWooCommerce { Url = url, ChiaveConsumatore = "ck", SegretoConsumatore = "cs" }.Configurato);

    [Fact]
    public async Task Le_letture_si_ritentano_sugli_errori_temporanei_con_le_credenziali()
    {
        var h = new Risposte((_, n) =>
        {
            if (n > 1) return Json("""{"id":12,"email":"mario@test.it"}""");
            var r = Json("{}", HttpStatusCode.ServiceUnavailable);
            r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.Zero);
            return r;
        });
        var cliente = await Woo(h).LeggiAsync("customers/12");

        Assert.Equal("mario@test.it", cliente.GetProperty("email").GetString());
        Assert.Equal(2, h.Richieste.Count);
        Assert.Equal("https://negozio.test/wp-json/wc/v3/customers/12", h.Richieste[0].RequestUri!.ToString());
        Assert.Equal("Basic", h.Richieste[0].Headers.Authorization!.Scheme);
        Assert.Equal("ck_1:cs_1", Encoding.UTF8.GetString(Convert.FromBase64String(h.Richieste[0].Headers.Authorization!.Parameter!)));
    }

    [Fact]
    public async Task Le_scritture_non_si_ritentano_per_non_creare_doppioni()
    {
        var h = new Risposte((_, _) => Json("""{"message":"occupato"}""", HttpStatusCode.ServiceUnavailable));
        var ex = await Assert.ThrowsAsync<ErroreWooCommerce>(() => Woo(h).ScriviAsync(HttpMethod.Post, "coupons", new { code = "X" }));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, ex.Stato);
        Assert.Contains("occupato", ex.Message);
        Assert.Single(h.Richieste);
    }

    [Fact]
    public async Task Gli_elenchi_seguono_tutte_le_pagine()
    {
        var h = new Risposte((r, n) =>
        {
            var risposta = Json(n == 1 ? """[{"id":1},{"id":2}]""" : """[{"id":3}]""");
            risposta.Headers.Add("X-WP-TotalPages", "2");
            return risposta;
        });
        var coupon = await Woo(h).TuttiAsync("coupons");

        Assert.Equal([1, 2, 3], coupon.Select(c => c.GetProperty("id").GetInt32()));
        Assert.EndsWith("coupons?per_page=100&page=2", h.Richieste[1].RequestUri!.ToString());
    }

    [Fact]
    public async Task Eliminare_un_coupon_gia_sparito_non_e_un_errore()
    {
        var h = new Risposte((_, _) => Json("""{"code":"woocommerce_rest_invalid_id"}""", HttpStatusCode.NotFound));
        await Woo(h).EliminaAsync("coupons/77");
        Assert.EndsWith("coupons/77?force=true", h.Richieste[0].RequestUri!.ToString());
        Assert.Equal(HttpMethod.Delete, h.Richieste[0].Method);
    }

    [Fact]
    public async Task Senza_https_WooCommerce_non_e_configurato()
    {
        var h = new Risposte((_, _) => Json("{}"));
        var woo = Woo(h, "http://negozio.test");
        Assert.False(woo.Configurato);
        await Assert.ThrowsAsync<ErroreWooCommerce>(() => woo.LeggiAsync("coupons"));
        Assert.Empty(h.Richieste);
    }

    [Fact]
    public void Il_coupon_per_WooCommerce_porta_policy_e_meta_del_vecchio_plugin()
    {
        var mario = new Collaboratore("Mario Rossi", "mario@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, DateTime.UtcNow);
        var c = new Coupon(CouponTests.Dati(sconto: 12.5m, durata: DurataSconto.AncheRinnovi, rinnovi: 5), mario, DateTime.UtcNow);
        var json = JsonSerializer.SerializeToElement(ServizioCoupon.CorpoWooCommerce(c, mario), JsonSerializerOptions.Web);
        var meta = json.GetProperty("meta_data").EnumerateArray().ToDictionary(m => m.GetProperty("key").GetString()!, m => m.GetProperty("value"));

        Assert.Equal("percent", json.GetProperty("discount_type").GetString());
        Assert.Equal("12.50", json.GetProperty("amount").GetString());
        Assert.Equal("portal", meta["_consulens_managed_by"].GetString());
        Assert.Equal(c.Id.ToString(), meta["_consulens_coupon_id"].GetString());
        var politica = meta["_consulens_coupon_policy"];
        Assert.Equal(1, politica.GetProperty("version").GetInt32());
        Assert.Equal("global", politica.GetProperty("mode").GetString());
        Assert.Equal(5, politica.GetProperty("renewal").GetProperty("amount").GetDecimal());
        Assert.Equal("first_year_then_renewal", meta["_ccm_discount_phase"].GetString());
        Assert.Equal("1", meta["_ccm_keep_on_renewals"].GetString());
        Assert.Equal(5, meta["_ccm_renewal_discount_percent"].GetDecimal());
        Assert.Equal("direct", meta["_ccm_coupon_type"].GetString());

        var stripe = ServizioCoupon.PromozioneStripe(c, mario);
        Assert.True(stripe.Ripetuta);
        Assert.Equal(12, stripe.MesiRipetizione);
        Assert.Equal("1", stripe.Metadata["consulens_affiliate"]);
        Assert.Equal(mario.Id.ToString(), stripe.Metadata["collaborator_id"]);
    }

    [Fact]
    public void Un_coupon_WooCommerce_del_vecchio_plugin_si_legge_con_proprietario_e_sconti()
    {
        var adesso = new DateTime(2026, 11, 27, 0, 0, 0, DateTimeKind.Utc);
        var woo = JsonDocument.Parse("""
            {"id":321,"code":"rossi20","discount_type":"percent","amount":"20.00","usage_limit":10,"usage_count":3,
             "date_expires_gmt":"2027-01-31T23:59:59","product_ids":[101],"excluded_product_ids":[],
             "meta_data":[{"key":"_ccm_collaborator_user_id","value":"55"},{"key":"_ccm_coupon_kind","value":"partner_cliente"},
                          {"key":"_ccm_keep_on_renewals","value":"1"},{"key":"_ccm_renewal_discount_percent","value":"8"},
                          {"key":"_ccm_initial_product_discount_percents","value":{"101":"25","abc":"3"}}]}
            """).RootElement;
        var letto = SincronizzazioneIntegrazioni.DaWooCommerce(woo, adesso)!;

        Assert.Equal("ROSSI20", letto.Dati.Codice);
        Assert.Equal(55, letto.Dati.IdProprietarioWordPress);
        Assert.Equal("partner_cliente", letto.Dati.TipoAffiliato);
        Assert.Equal(DurataSconto.AncheRinnovi, letto.Dati.Durata);
        Assert.Equal(8, letto.Dati.ScontoRinnovi);
        Assert.Equal(25, Assert.Single(letto.Dati.ScontiProdotto).Value);
        Assert.True(letto.Dati.Attivo);
        Assert.Equal(new DateTime(2027, 1, 31, 23, 59, 59, DateTimeKind.Utc), letto.Dati.ValidoFino);
        Assert.Equal(3, letto.Utilizzi);
        Assert.Equal("321", letto.IdEsterno);

        var negozio = JsonDocument.Parse("""{"id":9,"code":"BLACKFRIDAY","discount_type":"percent","amount":"30","meta_data":[]}""").RootElement;
        Assert.Null(SincronizzazioneIntegrazioni.DaWooCommerce(negozio, adesso));

        var esaurito = JsonDocument.Parse("""{"id":10,"code":"X1","discount_type":"fixed_cart","amount":"5","usage_limit":2,"usage_count":2,"meta_data":[{"key":"partner_owner","value":7}]}""").RootElement;
        Assert.False(SincronizzazioneIntegrazioni.DaWooCommerce(esaurito, adesso)!.Dati.Attivo);
    }

    [Fact]
    public void L_analisi_tiene_solo_servizi_del_catalogo_e_importi_validi()
    {
        var chiave = ServiziCatalogo.Noti.First().Chiave;
        var risposta = JsonDocument.Parse($$"""
            {"output":[{"type":"message","content":[{"type":"output_text","text":"{\"appliesToRenewals\":true,\"warnings\":[\" Tabella poco leggibile \",\"\"],\"items\":[{\"serviceKey\":\"{{chiave}}\",\"planLabel\":\"Plus\",\"valueMode\":\"percentage\",\"leadAmount\":10,\"directAmount\":-3,\"renewalLeadAmount\":null,\"renewalDirectAmount\":null,\"networkLeadAmount\":null,\"networkDirectAmount\":null,\"renewalNetworkLeadAmount\":null,\"renewalNetworkDirectAmount\":null,\"confidence\":1.7,\"evidence\":\"Art. 5\"},{\"serviceKey\":\"inventato\",\"planLabel\":\"\",\"valueMode\":\"fixed\",\"confidence\":0.5,\"evidence\":\"\"}]}"}]}]}
            """).RootElement;
        var a = AnalisiContrattiOpenAI.Normalizza(JsonDocument.Parse(AnalisiContrattiOpenAI.TestoRisposta(risposta)).RootElement);

        Assert.True(a.ValeAncheRinnovi);
        Assert.Equal(["Tabella poco leggibile"], a.Avvisi);
        var v = Assert.Single(a.Voci);
        Assert.Equal(ModoValore.Percentuale, v.Modo);
        Assert.Equal(10, v.Lead);
        Assert.Null(v.Diretto);
        Assert.Equal(1, v.Affidabilita);

        var schema = AnalisiContrattiOpenAI.Schema();
        var voce = schema["properties"]!["items"]!["items"]!;
        Assert.Equal(voce["properties"]!.AsObject().Count, voce["required"]!.AsArray().Count);
        Assert.Contains(chiave, voce["properties"]!["serviceKey"]!["enum"]!.AsArray().Select(x => x!.GetValue<string>()));
    }

    [Fact]
    public async Task L_analisi_rifiuta_un_file_che_non_e_un_PDF_senza_chiamare_OpenAI()
    {
        var h = new Risposte((_, _) => Json("{}"));
        var analisi = new AnalisiContrattiOpenAI(new HttpClient(h), Options.Create(new OpzioniOpenAI { Chiave = "sk-test" }), NullLogger<AnalisiContrattiOpenAI>.Instance);
        var ex = await Assert.ThrowsAsync<ErroreAnalisi>(() => analisi.AnalizzaAsync("ciao"u8.ToArray(), "x.pdf"));
        Assert.Contains("PDF", ex.Message);
        Assert.Empty(h.Richieste);
    }

    [Fact]
    public void Le_voci_dell_analisi_vanno_sui_prodotti_del_piano_indicato()
    {
        var servizio = ServiziCatalogo.Noti.First();
        VoceCatalogo Voce(int id, string variante) => new($"variation:{id}", 10, id, "Tenuta contabile", variante, $"Tenuta contabile · {variante}", "100", false, [], servizio);
        var catalogo = new List<VoceCatalogo> { Voce(1, "Piano: Start"), Voce(2, "Piano: Pro"), Voce(3, "Piano: Premium") };
        var analisi = new AnalisiContratto(false,
        [
            new VoceAnalisi(servizio.Chiave, "Plus", ModoValore.Fisso, 50, 80, null, null, 5, null, null, null, 0.9m, "Tabella A"),
            new VoceAnalisi("altro-servizio", "", ModoValore.Fisso, 1, 1, null, null, null, null, null, null, 0.5m, ""),
        ], []);
        var esito = EspansioneAnalisi.Espandi(analisi, catalogo);

        var riga = Assert.Single(esito.Righe);
        Assert.Equal(2, riga.Riga.VarianteId); // Plus = Pro
        Assert.Equal(80, riga.Riga.Diretto);
        Assert.Equal(80, riga.Riga.RinnovoDiretto); // rinnovo mancante = prima vendita
        Assert.Equal(5, riga.Riga.ReteLead);
        Assert.Contains(esito.Avvisi, a => a.Contains("Nessun prodotto WooCommerce"));
    }
}
