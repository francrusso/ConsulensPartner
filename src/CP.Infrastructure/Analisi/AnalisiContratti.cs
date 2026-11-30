using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Catalogo;
using CP.Domain.RegoleEconomiche;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.Analisi;

/// <summary>Analisi dei contratti con OpenAI (sezione "OpenAI"): la chiave va negli user-secrets o nelle variabili d'ambiente.</summary>
public sealed class OpzioniOpenAI
{
    public string? Chiave { get; set; }
    /// <summary>Modello dell'analisi, come <c>CONTRACT_ANALYSIS_MODEL</c> del vecchio portale.</summary>
    public string Modello { get; set; } = "gpt-6-astra";

    public bool Configurato => !string.IsNullOrWhiteSpace(Chiave);
}

/// <summary>Una retrocessione letta nel contratto, per servizio del catalogo e piano (Start, Plus, Premium…).</summary>
public sealed record VoceAnalisi(
    string ServizioChiave, string Piano, ModoValore Modo, decimal? Lead, decimal? Diretto, decimal? RinnovoLead, decimal? RinnovoDiretto,
    decimal? ReteLead, decimal? ReteDiretto, decimal? RinnovoReteLead, decimal? RinnovoReteDiretto, decimal Affidabilita, string Evidenza);

public sealed record AnalisiContratto(bool ValeAncheRinnovi, IReadOnlyList<VoceAnalisi> Voci, IReadOnlyList<string> Avvisi);

public sealed class ErroreAnalisi(string messaggio, Exception? causa = null) : Exception(messaggio, causa);

public interface IAnalisiContratti
{
    bool Configurata { get; }
    /// <summary>Chi legge il contratto, da mostrare allo staff (es. "Kimi (…, via OpenRouter)").</summary>
    string Fornitore { get; }
    /// <summary>Legge le tabelle economiche del PDF. Lancia <see cref="ErroreAnalisi"/> con un messaggio da mostrare.</summary>
    Task<AnalisiContratto> AnalizzaAsync(byte[] pdf, string nomeFile, CancellationToken ct = default);
}

/// <summary>
/// Come <c>app/api/admin/contracts/analyze</c> del vecchio portale: il PDF va alle Responses API di OpenAI con le istruzioni e
/// uno schema JSON rigido (le chiavi dei servizi sono quelle del catalogo). Il PDF non viene conservato (<c>store: false</c>).
/// </summary>
internal sealed class AnalisiContrattiOpenAI(HttpClient http, IOptions<OpzioniOpenAI> opzioni, ILogger<AnalisiContrattiOpenAI> logger) : IAnalisiContratti
{
    public const int MassimoByte = 20 * 1024 * 1024;

    public bool Configurata => opzioni.Value.Configurato;

    public string Fornitore => $"OpenAI ({opzioni.Value.Modello})";

    public async Task<AnalisiContratto> AnalizzaAsync(byte[] pdf, string nomeFile, CancellationToken ct = default)
    {
        if (!Configurata) throw new ErroreAnalisi("Analisi dei documenti non configurata: aggiungi la chiave OpenAI al server.");
        if (pdf.Length > MassimoByte) throw new ErroreAnalisi("Il PDF non può superare 20 MB.");
        if (pdf.Length < 5 || pdf[0] != '%' || pdf[1] != 'P' || pdf[2] != 'D' || pdf[3] != 'F' || pdf[4] != '-')
            throw new ErroreAnalisi("Il file selezionato non è un PDF valido.");

        var corpo = new JsonObject
        {
            ["model"] = opzioni.Value.Modello,
            ["store"] = false,
            ["input"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonArray(
                    new JsonObject
                    {
                        ["type"] = "input_file",
                        ["filename"] = nomeFile.Length > 180 ? nomeFile[..180] : nomeFile,
                        ["file_data"] = "data:application/pdf;base64," + Convert.ToBase64String(pdf),
                        ["detail"] = "high",
                    },
                    new JsonObject { ["type"] = "input_text", ["text"] = Istruzioni() }),
            }),
            ["text"] = new JsonObject
            {
                ["format"] = new JsonObject { ["type"] = "json_schema", ["name"] = "contract_payout_analysis", ["strict"] = true, ["schema"] = Schema() },
            },
        };
        using var richiesta = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses") { Content = JsonContent.Create(corpo) };
        richiesta.Headers.Authorization = new AuthenticationHeaderValue("Bearer", opzioni.Value.Chiave);
        JsonElement risposta;
        try
        {
            using var r = await http.SendAsync(richiesta, ct);
            risposta = await r.Content.ReadFromJsonAsync<JsonElement>(ct);
            if (!r.IsSuccessStatusCode)
            {
                logger.LogWarning("Analisi del contratto rifiutata da OpenAI: HTTP {Stato}", (int)r.StatusCode);
                var messaggio = risposta.ValueKind == JsonValueKind.Object && risposta.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String ? m.GetString() : null;
                throw new ErroreAnalisi(messaggio is null ? "Analisi del contratto non riuscita." : $"Analisi non riuscita: {messaggio}");
            }
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested) { throw new ErroreAnalisi("L'analisi ha impiegato troppo tempo. Riprova.", ex); }
        catch (HttpRequestException ex) { throw new ErroreAnalisi("Servizio di analisi non raggiungibile. Riprova.", ex); }
        catch (JsonException ex) { throw new ErroreAnalisi("La risposta di analisi non era valida. Riprova.", ex); }

        var testo = TestoRisposta(risposta);
        if (testo.Length == 0) throw new ErroreAnalisi("Il servizio non ha restituito dati utilizzabili.");
        try { return Normalizza(JsonDocument.Parse(testo).RootElement); }
        catch (JsonException ex) { throw new ErroreAnalisi("La risposta di analisi non era valida. Riprova.", ex); }
    }

    internal static string Istruzioni()
    {
        var catalogo = string.Join("\n", ServiziCatalogo.Noti.Select(s => $"- {s.Chiave}: {s.Nome}. Alias: {string.Join(", ", s.AliasContratti)}"));
        return $"""
            Analizza esclusivamente le tabelle e le clausole economiche del contratto di partnership allegato.
            Estrai le retrocessioni per prodotto o servizio, distinguendo lead segnalato, cliente diretto, rinnovi e compensi dalla rete subordinata.
            Usa valueMode "percentage" solo quando nel documento compare esplicitamente una percentuale; altrimenti usa "fixed".
            Quando una retrocessione e una percentuale (per esempio 3%), usa valueMode "percentage" per quella voce e scrivi il numero (3) negli importi: non lasciare null un importo presente nel contratto.
            Se per lo stesso servizio convivono importi fissi e percentuali, usa la forma degli importi della prima vendita e descrivi l'altra con i suoi valori in warnings.
            Le note richiamate da asterischi o rimandi (per esempio 3%***) vanno lette e riassunte in evidence.
            Per i servizi contabili con fatturazione mensile, trimestrale e annuale restituisci una sola riga per piano usando come importo fisso la base annuale. Il portale calcolera automaticamente le altre fatturazioni.
            Mantieni in planLabel il piano riconosciuto, per esempio Start/Easy, Plus/Pro, Premium/Business. Se non esiste un piano usa una stringa vuota.
            Non inventare importi. Usa null quando il dato non e presente. Non interpretare prezzi al cliente come retrocessioni.
            Usa esclusivamente una delle seguenti serviceKey:
            {catalogo}
            """;
    }

    private static readonly string[] Importi =
        ["leadAmount", "directAmount", "renewalLeadAmount", "renewalDirectAmount", "networkLeadAmount", "networkDirectAmount", "renewalNetworkLeadAmount", "renewalNetworkDirectAmount"];

    internal static JsonObject Schema()
    {
        JsonNode Numero() => new JsonObject { ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "number", ["minimum"] = 0 }, new JsonObject { ["type"] = "null" }) };
        var proprieta = new JsonObject
        {
            ["serviceKey"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(ServiziCatalogo.Noti.Select(s => (JsonNode)JsonValue.Create(s.Chiave)!).ToArray()) },
            ["planLabel"] = new JsonObject { ["type"] = "string" },
            ["valueMode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("fixed", "percentage") },
        };
        foreach (var i in Importi) proprieta[i] = Numero();
        proprieta["confidence"] = new JsonObject { ["type"] = "number", ["minimum"] = 0, ["maximum"] = 1 };
        proprieta["evidence"] = new JsonObject { ["type"] = "string" };
        return new JsonObject
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["properties"] = new JsonObject
            {
                ["appliesToRenewals"] = new JsonObject { ["type"] = "boolean" },
                ["items"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["additionalProperties"] = false,
                        ["properties"] = proprieta,
                        ["required"] = new JsonArray(proprieta.Select(p => (JsonNode)JsonValue.Create(p.Key)!).ToArray()),
                    },
                },
                ["warnings"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } },
            },
            ["required"] = new JsonArray("appliesToRenewals", "items", "warnings"),
        };
    }

    /// <summary>Il testo di tutte le parti di output della risposta (Responses API).</summary>
    internal static string TestoRisposta(JsonElement r)
    {
        if (r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("output", out var output) || output.ValueKind != JsonValueKind.Array) return "";
        var parti = new List<string>();
        foreach (var voce in output.EnumerateArray())
            if (voce.ValueKind == JsonValueKind.Object && voce.TryGetProperty("content", out var contenuto) && contenuto.ValueKind == JsonValueKind.Array)
                foreach (var parte in contenuto.EnumerateArray())
                    if (parte.ValueKind == JsonValueKind.Object && parte.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                        parti.Add(t.GetString()!);
        return string.Join("\n", parti);
    }

    /// <summary>Solo servizi del catalogo, importi non negativi, testi accorciati, al massimo 20 avvisi (<c>normalizeContractAnalysis</c>).</summary>
    internal static AnalisiContratto Normalizza(JsonElement r)
    {
        if (r.ValueKind != JsonValueKind.Object) throw new ErroreAnalisi("Risposta di analisi non valida.");
        var noti = ServiziCatalogo.Noti.Select(s => s.Chiave).ToHashSet();
        var voci = new List<VoceAnalisi>();
        if (r.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
            foreach (var v in items.EnumerateArray())
            {
                if (v.ValueKind != JsonValueKind.Object || Testo(v, "serviceKey") is not { } chiave || !noti.Contains(chiave)) continue;
                decimal? N(string nome) => v.TryGetProperty(nome, out var x) && x.ValueKind == JsonValueKind.Number && x.TryGetDecimal(out var d) && d >= 0 ? d : null;
                voci.Add(new VoceAnalisi(chiave, Corto(Testo(v, "planLabel"), 160), Testo(v, "valueMode") == "percentage" ? ModoValore.Percentuale : ModoValore.Fisso,
                    N("leadAmount"), N("directAmount"), N("renewalLeadAmount"), N("renewalDirectAmount"), N("networkLeadAmount"), N("networkDirectAmount"),
                    N("renewalNetworkLeadAmount"), N("renewalNetworkDirectAmount"), Math.Clamp(N("confidence") ?? 0, 0, 1), Corto(Testo(v, "evidence"), 500)));
            }
        var avvisi = r.TryGetProperty("warnings", out var w) && w.ValueKind == JsonValueKind.Array
            ? w.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!.Trim()).Where(x => x.Length > 0).Take(20).ToList()
            : [];
        return new AnalisiContratto(r.TryGetProperty("appliesToRenewals", out var rin) && rin.ValueKind == JsonValueKind.True, voci, avvisi);
    }

    private static string? Testo(JsonElement e, string nome) => e.TryGetProperty(nome, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string Corto(string? t, int massimo) { var s = (t ?? "").Trim(); return s.Length > massimo ? s[..massimo] : s; }
}
