using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace CP.Infrastructure.Analisi;

/// <summary>
/// Chi legge i contratti (sezione "Analisi"). <see cref="Fornitore"/> "OpenAI" usa le Responses API a pagamento (sezione
/// "OpenAI"); "Compatibile" usa qualsiasi servizio con le API Chat Completions di OpenAI: OpenRouter (anche i modelli
/// gratuiti ":free"; Kimi lì è a consumo), le API di Moonshot (Kimi), Groq o un modello locale con Ollama. Senza "Fornitore"
/// vale OpenAI se ha la chiave, altrimenti il compatibile. I modelli gratuiti di OpenRouter cambiano nel tempo: l'elenco
/// aggiornato è in https://openrouter.ai/models?max_price=0.
/// </summary>
public sealed class OpzioniAnalisi
{
    public string? Fornitore { get; set; }
    /// <summary>Indirizzo base delle API compatibili (senza <c>/chat/completions</c>).</summary>
    public string Url { get; set; } = "https://openrouter.ai/api/v1";
    public string Modello { get; set; } = "google/gemma-4-31b-it:free";
    /// <summary>
    /// Solo OpenRouter: modelli da provare in ordine se quello principale è limitato o non risponde (parametro <c>models</c>),
    /// separati da virgola. Di base altri gratuiti che leggono anche le immagini delle scansioni.
    /// </summary>
    public string ModelliRiserva { get; set; } = "google/gemma-4-26b-a4b-it:free,nvidia/nemotron-3.5-super-vl:free";
    /// <summary>Chiave del servizio; non serve per un modello locale (Ollama).</summary>
    public string? Chiave { get; set; }
    /// <summary>Caratteri del contratto mandati al modello: oltre, il testo si tronca e l'analisi lo segnala.</summary>
    public int MassimoCaratteri { get; set; } = 120_000;

    public IReadOnlyList<string> Riserve =>
        ModelliRiserva.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(m => m != Modello).Distinct().ToList();

    public bool UsaOpenAI(OpzioniOpenAI openAI) =>
        string.Equals(Fornitore, "OpenAI", StringComparison.OrdinalIgnoreCase) || (string.IsNullOrWhiteSpace(Fornitore) && openAI.Configurato);

    /// <summary>Un servizio sul computer stesso (Ollama) non vuole la chiave.</summary>
    public bool Locale => Uri.TryCreate(Url, UriKind.Absolute, out var u) && (u.IsLoopback || u.Host == "localhost");

    public bool Configurato => Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"
                               && !string.IsNullOrWhiteSpace(Modello) && (Locale || !string.IsNullOrWhiteSpace(Chiave));
}

/// <summary>
/// Analisi con un servizio compatibile con le Chat Completions di OpenAI. Il testo del PDF si estrae qui (PdfPig) e al
/// modello va solo il testo, con le stesse istruzioni e lo stesso schema JSON dell'analisi OpenAI; la risposta passa dalla
/// stessa normalizzazione. Un PDF scansionato (solo immagini) non ha testo e non si può leggere così.
/// </summary>
internal sealed class AnalisiContrattiCompatibile(HttpClient http, IOptions<OpzioniAnalisi> opzioni, ILogger<AnalisiContrattiCompatibile> logger)
    : IAnalisiContratti
{
    public bool Configurata => opzioni.Value.Configurato;

    public string Fornitore =>
        $"{opzioni.Value.Modello} ({(Host == "openrouter.ai" ? "OpenRouter" : opzioni.Value.Locale ? "sul server" : Host)}"
        + $"{(opzioni.Value.Modello.EndsWith(":free", StringComparison.Ordinal) ? ", gratuito" : "")})";

    private string Host => Uri.TryCreate(opzioni.Value.Url, UriKind.Absolute, out var u) ? u.Host : opzioni.Value.Url;

    public async Task<AnalisiContratto> AnalizzaAsync(byte[] pdf, string nomeFile, CancellationToken ct = default)
    {
        if (!Configurata) throw new ErroreAnalisi("Analisi dei documenti non configurata: indica servizio, modello e chiave nella sezione \"Analisi\".");
        if (pdf.Length > AnalisiContrattiOpenAI.MassimoByte) throw new ErroreAnalisi("Il PDF non può superare 20 MB.");
        var letto = LeggiPdf(pdf);
        var avvisi = new List<string>();
        var nome = nomeFile.Length > 180 ? nomeFile[..180] : nomeFile;
        JsonNode messaggio;
        string comeLeggere;
        if (letto.Pagine.Count == 0)
        {
            var testo = letto.Testo;
            if (testo.Length > opzioni.Value.MassimoCaratteri)
            {
                testo = testo[..opzioni.Value.MassimoCaratteri];
                avvisi.Add("Il contratto è molto lungo: è stata letta solo la prima parte. Controlla le tabelle delle pagine finali.");
            }
            messaggio = $"Contratto \"{nome}\":\n\n{testo}";
            comeLeggere = "Il testo del contratto è riportato nel messaggio dell'utente, pagina per pagina.";
        }
        else
        {
            // Scansione: le pagine vanno al modello come immagini (serve un modello che legge le immagini).
            var parti = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = $"Contratto \"{nome}\", scansionato: le pagine sono le immagini seguenti, in ordine." });
            foreach (var (tipo, dati) in letto.Pagine)
                parti.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = $"data:{tipo};base64,{Convert.ToBase64String(dati)}" } });
            messaggio = parti;
            comeLeggere = "Il contratto è una scansione: leggi il testo dalle immagini delle pagine allegate dall'utente.";
            avvisi.Add("Contratto letto dalle immagini della scansione: controlla gli importi con attenzione.");
        }

        var istruzioni = AnalisiContrattiOpenAI.Istruzioni()
                         + "\n" + comeLeggere
                         + "\nRispondi solo con un oggetto JSON valido, senza altro testo, che rispetti questo JSON Schema:\n"
                         + AnalisiContrattiOpenAI.Schema().ToJsonString();
        var corpo = new JsonObject
        {
            ["model"] = opzioni.Value.Modello,
            ["temperature"] = 0,
            ["response_format"] = new JsonObject { ["type"] = "json_object" },
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = istruzioni },
                new JsonObject { ["role"] = "user", ["content"] = messaggio }),
        };
        // OpenRouter passa da solo ai modelli di riserva se il principale è limitato o non risponde.
        if (Host == "openrouter.ai" && opzioni.Value.Riserve.Count > 0)
            corpo["models"] = new JsonArray([JsonValue.Create(opzioni.Value.Modello), .. opzioni.Value.Riserve.Select(m => JsonValue.Create(m))]);
        using var richiesta = new HttpRequestMessage(HttpMethod.Post, $"{opzioni.Value.Url.TrimEnd('/')}/chat/completions") { Content = JsonContent.Create(corpo) };
        if (!string.IsNullOrWhiteSpace(opzioni.Value.Chiave)) richiesta.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opzioni.Value.Chiave);

        JsonElement risposta;
        try
        {
            using var r = await http.SendAsync(richiesta, ct);
            var grezza = await r.Content.ReadAsStringAsync(ct);
            risposta = grezza.Length > 0 ? JsonDocument.Parse(grezza).RootElement.Clone() : default;
            if (!r.IsSuccessStatusCode)
            {
                var dettaglio = MessaggioErrore(risposta);
                logger.LogWarning("Analisi del contratto rifiutata da {Servizio}: HTTP {Stato} {Dettaglio}", Host, (int)r.StatusCode, dettaglio);
                throw new ErroreAnalisi(Messaggio(r.StatusCode, dettaglio));
            }
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new ErroreAnalisi("L'analisi ha impiegato troppo tempo. Riprova.", ex); }
        catch (HttpRequestException ex) { throw new ErroreAnalisi("Servizio di analisi non raggiungibile. Riprova.", ex); }
        catch (JsonException ex) { throw new ErroreAnalisi("La risposta di analisi non era valida. Riprova.", ex); }

        var contenuto = Contenuto(risposta);
        if (contenuto.Length == 0) throw new ErroreAnalisi("Il servizio non ha restituito dati utilizzabili. Riprova.");
        if (risposta.TryGetProperty("model", out var usato) && usato.ValueKind == JsonValueKind.String && usato.GetString() is { } m
            && !m.StartsWith(opzioni.Value.Modello.Replace(":free", ""), StringComparison.Ordinal))
            avvisi.Add($"Il modello principale non era disponibile: ha letto il contratto {m}.");
        try
        {
            var analisi = AnalisiContrattiOpenAI.Normalizza(JsonDocument.Parse(SoloJson(contenuto)).RootElement);
            return avvisi.Count == 0 ? analisi : analisi with { Avvisi = [.. avvisi, .. analisi.Avvisi] };
        }
        catch (JsonException ex) { throw new ErroreAnalisi("La risposta di analisi non era valida. Riprova.", ex); }
    }

    public const int MassimoPagineScansione = 20;
    public const long MassimoByteScansione = 15 * 1024 * 1024;

    /// <summary>Il testo del PDF, oppure, se è una scansione, le immagini delle pagine (JPEG così come sono, il resto in PNG).</summary>
    internal sealed record PdfLetto(string Testo, IReadOnlyList<(string Tipo, byte[] Dati)> Pagine);

    /// <summary>
    /// Il testo del PDF pagina per pagina, nell'ordine di lettura. Se il testo è quasi assente (una scansione) restituisce le
    /// immagini delle pagine. Errore chiaro se è cifrato, troppo grande o senza testo né immagini leggibili.
    /// </summary>
    internal static PdfLetto LeggiPdf(byte[] pdf)
    {
        if (pdf.Length < 5 || !pdf.AsSpan(0, 5).SequenceEqual("%PDF-"u8)) throw new ErroreAnalisi("Il file selezionato non è un PDF valido.");
        var testo = new StringBuilder();
        var pagine = new List<(string, byte[])>();
        try
        {
            using var documento = PdfDocument.Open(pdf);
            foreach (var pagina in documento.GetPages())
            {
                testo.Append("--- Pagina ").Append(pagina.Number).AppendLine(" ---");
                testo.AppendLine(ContentOrderTextExtractor.GetText(pagina));
                foreach (var immagine in pagina.GetImages())
                {
                    var grezza = immagine.RawBytes;
                    if (grezza.Length > 3 && grezza[0] == 0xFF && grezza[1] == 0xD8) pagine.Add(("image/jpeg", grezza.ToArray()));
                    else if (immagine.TryGetPng(out var png)) pagine.Add(("image/png", png));
                }
            }
        }
        catch (PdfDocumentEncryptedException ex) { throw new ErroreAnalisi("Il PDF è protetto da password: serve una copia senza protezione.", ex); }
        catch (Exception ex) when (ex is PdfDocumentFormatException or InvalidOperationException or ArgumentException or IndexOutOfRangeException)
        {
            throw new ErroreAnalisi("Il PDF non si riesce a leggere.", ex);
        }
        var risultato = testo.ToString();
        if (risultato.Count(c => !char.IsWhiteSpace(c) && c != '-') >= 200) return new PdfLetto(risultato, []);
        if (pagine.Count == 0)
            throw new ErroreAnalisi("Il PDF non contiene testo né immagini leggibili (forse una scansione in un formato non supportato): serve un PDF con il testo selezionabile.");
        if (pagine.Count > MassimoPagineScansione || pagine.Sum(p => (long)p.Item2.Length) > MassimoByteScansione)
            throw new ErroreAnalisi($"La scansione è troppo grande per la lettura ({pagine.Count} immagini, {pagine.Sum(p => (long)p.Item2.Length) / 1024d / 1024:0.0} MB): "
                                    + $"al massimo {MassimoPagineScansione} pagine e {MassimoByteScansione / 1024 / 1024} MB, oppure un PDF con il testo selezionabile.");
        return new PdfLetto(risultato, pagine);
    }

    /// <summary>Il testo della prima scelta (<c>choices[0].message.content</c>).</summary>
    internal static string Contenuto(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty("choices", out var scelte) && scelte.ValueKind == JsonValueKind.Array && scelte.GetArrayLength() > 0
        && scelte[0].TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.Object && m.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.String
            ? c.GetString()!.Trim()
            : "";

    /// <summary>Solo l'oggetto JSON: alcuni modelli lo racchiudono in un blocco <c>```json</c> o ci scrivono attorno.</summary>
    internal static string SoloJson(string testo)
    {
        var inizio = testo.IndexOf('{');
        var fine = testo.LastIndexOf('}');
        return inizio >= 0 && fine > inizio ? testo[inizio..(fine + 1)] : testo;
    }

    private static string? MessaggioErrore(JsonElement r) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty("error", out var e)
            ? e.ValueKind == JsonValueKind.Object && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString()
            : e.ValueKind == JsonValueKind.String ? e.GetString() : null
            : null;

    private static string Messaggio(HttpStatusCode stato, string? dettaglio) => stato switch
    {
        HttpStatusCode.Unauthorized => $"Chiave del servizio di analisi non valida{(dettaglio is null ? "" : $" ({Corto(dettaglio)})")}.",
        HttpStatusCode.Forbidden => $"Il servizio di analisi ha rifiutato la richiesta: {(dettaglio is null ? "accesso negato" : Corto(dettaglio))}",
        HttpStatusCode.TooManyRequests => $"Limite di letture gratuite raggiunto per ora{(dettaglio is null ? "" : $" ({Corto(dettaglio)})")}: riprova tra qualche minuto.",
        HttpStatusCode.PaymentRequired => "Il servizio chiede credito per questo modello: scegli un modello gratuito (\":free\").",
        HttpStatusCode.NotFound when dettaglio?.Contains("data policy", StringComparison.OrdinalIgnoreCase) == true =>
            "OpenRouter non usa modelli gratuiti finché non li abiliti nelle impostazioni sulla privacy (Settings → Privacy).",
        _ => dettaglio is null ? "Analisi del contratto non riuscita." : $"Analisi non riuscita: {Corto(dettaglio)}",
    };

    private static string Corto(string t) => t.Length > 300 ? t[..300] : t;
}
