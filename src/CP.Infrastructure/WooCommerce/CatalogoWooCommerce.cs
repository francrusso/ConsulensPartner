using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CP.Domain.Catalogo;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.WooCommerce;

/// <summary>
/// Connessione alle API REST di WooCommerce (sezione "WooCommerce"). Chiave e segreto vanno negli user-secrets o nelle
/// variabili d'ambiente: la chiave deve appartenere a un utente con permessi di gestione di WooCommerce.
/// </summary>
public sealed class OpzioniWooCommerce
{
    public string? Url { get; set; }
    public string? ChiaveConsumatore { get; set; }
    public string? SegretoConsumatore { get; set; }

    public bool Configurato => Uri.TryCreate(Url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
                               && !string.IsNullOrWhiteSpace(ChiaveConsumatore) && !string.IsNullOrWhiteSpace(SegretoConsumatore);
}

/// <summary>Prodotti e varianti pubblicati in WooCommerce, pronti da aggiungere a una regola economica per prodotto.</summary>
public interface ICatalogoProdotti
{
    bool Disponibile { get; }
    /// <summary>Le voci del catalogo, ordinate per etichetta. Lancia <see cref="ErroreCatalogo"/> se WooCommerce non risponde.</summary>
    Task<IReadOnlyList<VoceCatalogo>> VociAsync(CancellationToken ct = default);
}

public sealed class ErroreCatalogo(string messaggio, Exception? causa = null) : Exception(messaggio, causa);

/// <summary>
/// Catalogo letto da WooCommerce, come <c>lib/integrations/product-catalog.ts</c> del vecchio portale: i prodotti senza
/// varianti sono una voce; le varianti con l'attributo "Fatturazione" si raggruppano in una voce a fatturazione automatica
/// (con i mesi di ogni variante); le altre varianti sono voci singole. Il risultato resta in memoria 30 minuti.
/// </summary>
internal sealed class CatalogoWooCommerce(HttpClient http, IOptions<OpzioniWooCommerce> opzioni, IMemoryCache cache,
    ILogger<CatalogoWooCommerce> logger) : ICatalogoProdotti
{
    private const string ChiaveCache = "catalogo-woocommerce";
    private static readonly SemaphoreSlim Lettura = new(1, 1);
    private readonly OpzioniWooCommerce _o = opzioni.Value;

    public bool Disponibile => _o.Configurato;

    public async Task<IReadOnlyList<VoceCatalogo>> VociAsync(CancellationToken ct = default)
    {
        if (!Disponibile) return [];
        if (cache.TryGetValue(ChiaveCache, out IReadOnlyList<VoceCatalogo>? voci) && voci is not null) return voci;
        await Lettura.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(ChiaveCache, out voci) && voci is not null) return voci;
            voci = await CostruisciAsync(ct);
            cache.Set(ChiaveCache, voci, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30), Size = 1 });
            return voci;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogWarning(ex, "Catalogo WooCommerce non disponibile");
            throw new ErroreCatalogo("Il catalogo di WooCommerce non risponde: riprova tra poco o inserisci il prodotto a mano.", ex);
        }
        finally
        {
            Lettura.Release();
        }
    }

    private async Task<IReadOnlyList<VoceCatalogo>> CostruisciAsync(CancellationToken ct)
    {
        var voci = new List<VoceCatalogo>();
        foreach (var prodotto in await TuttiAsync<ProdottoWoo>("products?status=publish", ct))
        {
            if (prodotto.Variations is not { Count: > 0 })
            {
                voci.Add(Voce($"product:{prodotto.Id}", prodotto.Id, null, prodotto.Name, "", prodotto.Price, false, []));
                continue;
            }
            var varianti = (await TuttiAsync<VarianteWoo>($"products/{prodotto.Id}/variations", ct)).Where(v => v.Status == "publish").ToList();
            var gruppi = new Dictionary<string, (string Nome, List<(VarianteWoo Variante, string Etichetta)> Varianti)>();
            foreach (var v in varianti)
            {
                var fatturazione = v.Attributes.FirstOrDefault(EFatturazione);
                var altri = v.Attributes.Where(a => !ReferenceEquals(a, fatturazione)).ToList();
                var nomeAltri = string.Join(" · ", altri.Select(a => $"{a.Name}: {a.Option}"));
                if (fatturazione is not null)
                {
                    var chiave = string.Join("|", altri.Select(a => $"{(a.Slug is { Length: > 0 } s ? s : a.Name)}:{a.Option}")) is { Length: > 0 } k ? k : "default";
                    if (!gruppi.TryGetValue(chiave, out var gruppo)) gruppi[chiave] = gruppo = (nomeAltri, []);
                    gruppo.Varianti.Add((v, fatturazione.Option));
                }
                else
                {
                    var nome = v.Attributes.Count > 0 ? string.Join(" · ", v.Attributes.Select(a => $"{a.Name}: {a.Option}")) : v.Name;
                    voci.Add(Voce($"variation:{v.Id}", prodotto.Id, v.Id, prodotto.Name, nome, v.Price, false, []));
                }
            }
            foreach (var (nome, gruppo) in gruppi.Values)
            {
                var ids = string.Join("-", gruppo.Select(g => g.Variante.Id).Order());
                var fatturazioni = gruppo.Select(g => new VarianteCatalogo(g.Variante.Id, g.Etichetta, Mesi(g.Variante, g.Etichetta), g.Variante.Price))
                    .OrderBy(f => f.Mesi).ToList();
                voci.Add(Voce($"billing:{prodotto.Id}:{ids}", prodotto.Id, null, prodotto.Name, nome, "", true, fatturazioni));
            }
        }
        return voci.OrderBy(v => v.Etichetta, StringComparer.Create(CultureInfo.GetCultureInfo("it-IT"), ignoreCase: true)).ToList();
    }

    private static VoceCatalogo Voce(string chiave, int prodottoId, int? varianteId, string nomeProdotto, string nomeVariante, string prezzo,
        bool automatica, IReadOnlyList<VarianteCatalogo> fatturazioni)
    {
        var etichetta = nomeVariante.Length > 0 ? $"{nomeProdotto} · {nomeVariante}" : nomeProdotto;
        if (automatica) etichetta += " · Fatturazione automatica";
        return new VoceCatalogo(chiave, prodottoId, varianteId, nomeProdotto, nomeVariante, etichetta, prezzo, automatica, fatturazioni,
            ServiziCatalogo.Classifica(nomeProdotto));
    }

    private static bool EFatturazione(AttributoWoo a) =>
        a.Name.Trim().Equals("fatturazione", StringComparison.OrdinalIgnoreCase) || (a.Slug ?? "").Contains("fatturazione", StringComparison.OrdinalIgnoreCase);

    /// <summary>Mesi di una variante: dai meta di WooCommerce Subscriptions, altrimenti dal nome (annuale, mensile…); 12 se non si capisce.</summary>
    internal static decimal Mesi(VarianteWoo v, string etichetta)
    {
        var meta = v.MetaData.ToDictionary(m => m.Key, m => m.Value.ValueKind == JsonValueKind.String ? m.Value.GetString() : m.Value.ToString());
        if (decimal.TryParse(meta.GetValueOrDefault("_subscription_period_interval"), NumberStyles.Number, CultureInfo.InvariantCulture, out var intervallo) && intervallo > 0)
        {
            switch ((meta.GetValueOrDefault("_subscription_period") ?? "").ToLowerInvariant())
            {
                case "year": return intervallo * 12;
                case "month": return intervallo;
                case "week": return Math.Round(intervallo * 12 / 52, 4);
                case "day": return Math.Round(intervallo * 12 / 365, 4);
            }
        }
        var e = etichetta.Trim().ToLowerInvariant();
        if (e.Contains("triennal")) return 36;
        if (e.Contains("biennal")) return 24;
        if (e.Contains("annual")) return 12;
        if (e.Contains("semestral")) return 6;
        if (e.Contains("trimestral")) return 3;
        if (e.Contains("mensil")) return 1;
        return 12;
    }

    private async Task<List<T>> TuttiAsync<T>(string percorso, CancellationToken ct)
    {
        var tutti = new List<T>();
        for (var pagina = 1; ; pagina++)
        {
            using var richiesta = new HttpRequestMessage(HttpMethod.Get,
                $"{_o.Url!.TrimEnd('/')}/wp-json/wc/v3/{percorso}{(percorso.Contains('?') ? '&' : '?')}per_page=100&page={pagina}");
            richiesta.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_o.ChiaveConsumatore}:{_o.SegretoConsumatore}")));
            using var risposta = await http.SendAsync(richiesta, ct);
            if (!risposta.IsSuccessStatusCode) throw new HttpRequestException($"WooCommerce HTTP {(int)risposta.StatusCode}");
            tutti.AddRange(await risposta.Content.ReadFromJsonAsync<List<T>>(Json, ct) ?? []);
            var pagine = risposta.Headers.TryGetValues("X-WP-TotalPages", out var valori) && int.TryParse(valori.FirstOrDefault(), out var n) ? n : 1;
            if (pagina >= pagine) return tutti;
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    internal sealed record ProdottoWoo(int Id, string Name, string Price, List<int>? Variations);
    internal sealed record VarianteWoo(int Id, string Status, string Name, string Price, List<AttributoWoo> Attributes, List<MetaWoo> MetaData);
    internal sealed record AttributoWoo(string Name, string? Slug, string Option);
    internal sealed record MetaWoo(string Key, JsonElement Value);
}
