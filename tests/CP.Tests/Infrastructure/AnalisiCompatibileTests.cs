using System.Net;
using System.Text;
using System.Text.Json;
using CP.Domain.Catalogo;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Analisi;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace CP.Tests.Infrastructure;

/// <summary>Lettura dei contratti con un servizio compatibile con le Chat Completions (OpenRouter gratuito, Kimi, Ollama…).</summary>
public sealed class AnalisiCompatibileTests
{
    private sealed class Risposte(Func<HttpRequestMessage, string, (HttpStatusCode, string)> rispondi) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Richiesta, string Corpo)> Ricevute { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var corpo = await request.Content!.ReadAsStringAsync(cancellationToken);
            Ricevute.Add((request, corpo));
            var (stato, risposta) = rispondi(request, corpo);
            return new HttpResponseMessage(stato) { Content = new StringContent(risposta, Encoding.UTF8, "application/json") };
        }
    }

    /// <summary>Un PDF vero con del testo, come un contratto con la tabella delle retrocessioni.</summary>
    private static byte[] PdfContratto(params string[] righe)
    {
        var builder = new PdfDocumentBuilder();
        var pagina = builder.AddPage(PageSize.A4);
        var font = builder.AddStandard14Font(Standard14Font.Helvetica);
        var y = 780d;
        foreach (var r in righe) { pagina.AddText(r, 10, new UglyToad.PdfPig.Core.PdfPoint(40, y), font); y -= 14; }
        return builder.Build();
    }

    private static readonly byte[] Contratto = PdfContratto(
        "CONTRATTO DI PARTNERSHIP N. PART-2026-6",
        "Allegato A - Retrocessioni al partner per ogni cliente acquisito.",
        "Tenuta contabile regime forfettario, piano Start: cliente diretto 50 euro, lead segnalato 30 euro.",
        "Le retrocessioni valgono anche sui rinnovi annuali successivi al primo anno di servizio.",
        "Dalla rete subordinata: 10 euro per ogni cliente diretto acquisito dai collaboratori della rete.",
        "I pagamenti avvengono entro il mese successivo alla data di incasso della fattura del cliente.");

    private static AnalisiContrattiCompatibile Analisi(Risposte h, OpzioniAnalisi? o = null) =>
        new(new HttpClient(h), Options.Create(o ?? new OpzioniAnalisi { Chiave = "sk-or-prova" }), NullLogger<AnalisiContrattiCompatibile>.Instance);

    private static string Risposta(string contenuto) =>
        JsonSerializer.Serialize(new { choices = new[] { new { message = new { role = "assistant", content = contenuto } } } });

    [Fact]
    public async Task Manda_a_OpenRouter_il_testo_del_PDF_e_legge_la_proposta()
    {
        var chiave = ServiziCatalogo.Noti.First().Chiave;
        var h = new Risposte((_, _) => (HttpStatusCode.OK, Risposta(
            $$"""
            Ecco l'analisi:
            ```json
            {"appliesToRenewals":true,"items":[{"serviceKey":"{{chiave}}","planLabel":"Start","valueMode":"fixed","leadAmount":30,"directAmount":50,
              "renewalLeadAmount":null,"renewalDirectAmount":null,"networkLeadAmount":null,"networkDirectAmount":10,"renewalNetworkLeadAmount":null,
              "renewalNetworkDirectAmount":null,"confidence":0.9,"evidence":"cliente diretto 50 euro, lead segnalato 30 euro"},
              {"serviceKey":"inventato","planLabel":"","valueMode":"fixed","leadAmount":1,"directAmount":1,"renewalLeadAmount":null,"renewalDirectAmount":null,
              "networkLeadAmount":null,"networkDirectAmount":null,"renewalNetworkLeadAmount":null,"renewalNetworkDirectAmount":null,"confidence":0.1,"evidence":""}],
             "warnings":["Verificare i rinnovi"]}
            ```
            """)));
        var analisi = Analisi(h);
        Assert.True(analisi.Configurata);
        Assert.Equal("google/gemma-4-31b-it:free (OpenRouter, gratuito)", analisi.Fornitore);
        Assert.Equal("moonshotai/kimi-k2.6 (OpenRouter)", Analisi(h, new OpzioniAnalisi { Modello = "moonshotai/kimi-k2.6", Chiave = "k" }).Fornitore);

        var a = await analisi.AnalizzaAsync(Contratto, "PART-2026-6.pdf");

        var (richiesta, corpo) = Assert.Single(h.Ricevute);
        Assert.Equal("https://openrouter.ai/api/v1/chat/completions", richiesta.RequestUri!.ToString());
        Assert.Equal("Bearer sk-or-prova", richiesta.Headers.Authorization!.ToString());
        var json = JsonDocument.Parse(corpo).RootElement;
        Assert.Equal("google/gemma-4-31b-it:free", json.GetProperty("model").GetString());
        // Riserve gratuite: OpenRouter le prova se il principale è limitato.
        Assert.Equal(["google/gemma-4-31b-it:free", "google/gemma-4-26b-a4b-it:free", "nvidia/nemotron-3.5-super-vl:free"],
            json.GetProperty("models").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal("json_object", json.GetProperty("response_format").GetProperty("type").GetString());
        var utente = json.GetProperty("messages")[1].GetProperty("content").GetString()!;
        Assert.Contains("cliente diretto 50 euro", utente);     // il testo estratto dal PDF, non il PDF
        Assert.Contains("--- Pagina 1 ---", utente);
        Assert.Contains("serviceKey", json.GetProperty("messages")[0].GetProperty("content").GetString());

        var voce = Assert.Single(a.Voci);                       // il servizio inventato si scarta
        Assert.Equal((chiave, ModoValore.Fisso, 50m, 30m, 10m), (voce.ServizioChiave, voce.Modo, voce.Diretto!.Value, voce.Lead!.Value, voce.ReteDiretto!.Value));
        Assert.True(a.ValeAncheRinnovi);
        Assert.Equal(["Verificare i rinnovi"], a.Avvisi);
    }

    [Fact]
    public async Task Gli_errori_si_spiegano_in_italiano()
    {
        async Task<string> Errore(HttpStatusCode stato, string corpo) =>
            (await Assert.ThrowsAsync<ErroreAnalisi>(() => Analisi(new Risposte((_, _) => (stato, corpo))).AnalizzaAsync(Contratto, "c.pdf"))).Message;

        Assert.Contains("Limite di letture gratuite raggiunto per ora (google/gemma-4-31b-it:free is temporarily rate-limited upstream)",
            await Errore(HttpStatusCode.TooManyRequests, """{"error":{"message":"google/gemma-4-31b-it:free is temporarily rate-limited upstream"}}"""));
        Assert.Contains("Privacy", await Errore(HttpStatusCode.NotFound, """{"error":{"message":"No endpoints found matching your data policy"}}"""));
        Assert.Equal("Chiave del servizio di analisi non valida (User not found.).", await Errore(HttpStatusCode.Unauthorized, """{"error":{"message":"User not found."}}"""));
        Assert.Contains("rifiutato la richiesta: Your input was flagged", await Errore(HttpStatusCode.Forbidden, """{"error":{"message":"Your input was flagged"}}"""));
        Assert.Contains("dati utilizzabili", await Errore(HttpStatusCode.OK, """{"choices":[]}"""));

        // Un PDF senza testo (scansione) non parte nemmeno: nessuna chiamata.
        var h = new Risposte((_, _) => (HttpStatusCode.OK, Risposta("{}")));
        var scansione = await Assert.ThrowsAsync<ErroreAnalisi>(() => Analisi(h).AnalizzaAsync(PdfContratto("Firma"), "scan.pdf"));
        Assert.Contains("scansione", scansione.Message);
        Assert.Empty(h.Ricevute);
        Assert.Contains("non è un PDF", (await Assert.ThrowsAsync<ErroreAnalisi>(() => Analisi(h).AnalizzaAsync("ciao"u8.ToArray(), "x.pdf"))).Message);
    }

    [Fact]
    public async Task Una_scansione_si_manda_come_immagini_delle_pagine()
    {
        // Una pagina con solo un'immagine (come le fotocopiatrici), senza testo.
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");
        var builder = new PdfDocumentBuilder();
        foreach (var _ in Enumerable.Range(0, 2))
            builder.AddPage(PageSize.A4).AddPng(png, new UglyToad.PdfPig.Core.PdfRectangle(0, 0, 595, 842));
        var scansione = builder.Build();

        var h = new Risposte((_, _) => (HttpStatusCode.OK, Risposta("""{"appliesToRenewals":false,"items":[],"warnings":[]}""")));
        var a = await Analisi(h).AnalizzaAsync(scansione, "scansione.pdf");

        var json = JsonDocument.Parse(Assert.Single(h.Ricevute).Corpo).RootElement;
        var parti = json.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(JsonValueKind.Array, parti.ValueKind);
        Assert.Equal(3, parti.GetArrayLength());                 // il testo con le istruzioni e le due pagine
        Assert.StartsWith("data:image/png;base64,", parti[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Contains("scansione", json.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Contains(a.Avvisi, x => x.Contains("immagini della scansione"));
    }

    [Fact]
    public void Configurazione_senza_chiave_solo_per_un_modello_locale()
    {
        Assert.False(new OpzioniAnalisi().Configurato);
        Assert.True(new OpzioniAnalisi { Url = "http://localhost:11434/v1", Modello = "qwen2.5:14b" }.Configurato);
        Assert.False(new OpzioniAnalisi { Url = "https://api.moonshot.ai/v1", Modello = "kimi-k2-turbo-preview" }.Configurato);
        // Con la chiave OpenAI e senza scelta resta OpenAI (com'era); "Compatibile" lo cambia.
        var openAi = new OpzioniOpenAI { Chiave = "sk-x" };
        Assert.True(new OpzioniAnalisi().UsaOpenAI(openAi));
        Assert.False(new OpzioniAnalisi { Fornitore = "Compatibile" }.UsaOpenAI(openAi));
        Assert.False(new OpzioniAnalisi().UsaOpenAI(new OpzioniOpenAI()));
    }
}
