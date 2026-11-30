using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Campagne;
using CP.Domain.Common;
using CP.Infrastructure.WooCommerce;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Campagne Revolut senza PHP nostro (fase 10, <c>docs/senza-php.md</c>): ogni codice è un coupon nativo di WooCommerce
/// monouso, al 100% sui tre prodotti di prova, creato e tenuto allineato dal portale con le API. Prove e conversioni si
/// ricavano dagli ordini. Il testo del codice è visibile nell'admin di WooCommerce: per questo i codici nuovi sono lunghi.
/// </summary>
public sealed class CampagneNative(IClienteWooCommerce woo, TimeProvider orologio)
{
    /// <summary>WooCommerce accetta al massimo 100 elementi per chiamata <c>batch</c>.</summary>
    public const int Blocco = 100;
    private static readonly HashSet<string> Pagati = ["processing", "completed"];
    private static readonly HashSet<string> Falliti = ["failed", "cancelled", "trash", "checkout-draft"];

    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    // ---------------------------------------------------------------- Coupon

    /// <summary>
    /// Il coupon nativo di un codice. Un codice non utilizzabile (campagna, lotto o codice disattivati o eliminati,
    /// codice revocato) "scade ieri": WooCommerce non accetta più nuovi utilizzi, come per i coupon partner disattivati.
    /// Così anche un codice con la prova già confermata: il giorno del cambio i vecchi codici usati col plugin diventano
    /// coupon nativi con zero utilizzi, e altrimenti si potrebbero usare un'altra volta.
    /// Senza <paramref name="testo"/> è un aggiornamento: il codice non cambia.
    /// </summary>
    internal static JsonObject Coupon(CodiceCampagna c, string? testo, LottoCodici l, Campagna k, DateTime adesso)
    {
        var prove = k.Configurazione.ProdottiProva;
        var scadenza = c.Utilizzabile(l, k) && !c.Utilizzo.AcquistoConfermato ? c.ScadenzaEffettiva(l) : adesso.Date.AddDays(-1);
        var o = new JsonObject
        {
            ["discount_type"] = "percent",
            ["amount"] = "100",
            ["individual_use"] = true,
            ["product_ids"] = new JsonArray(prove.Forfettario, prove.Semplificato, prove.Ordinario),
            ["usage_limit"] = 1,
            ["usage_limit_per_user"] = 1,
            // date_expires_gmt è in sola lettura (WooCommerce lo ignora): si scrive date_expires con l'ora UTC esplicita;
            // il testo vuoto toglie la scadenza (null la lascerebbe com'era).
            ["date_expires"] = Scadenza(scadenza),
            ["description"] = $"Revolut {l.Piano?.Nome() ?? "codice"} · {k.Nome}",
        };
        if (testo is not null)
        {
            o["code"] = testo;
            o["meta_data"] = new JsonArray(new JsonObject { ["key"] = "_consulens_campaign_code_id", ["value"] = c.Id.ToString() });
        }
        if (c.IdCouponWoo is { } id) o["id"] = id;
        return o;
    }

    /// <summary>
    /// Crea i coupon dei codici non ancora collegati e aggiorna gli altri, a blocchi di 100. Un codice già presente con lo
    /// stesso testo (un tentativo precedente interrotto a metà) si ritrova per codice e si collega: ripetere è sicuro.
    /// </summary>
    public async Task SincronizzaAsync(Campagna k, LottoCodici l, IReadOnlyList<CodiceCampagna> codici, Func<CodiceCampagna, string?> testo)
    {
        foreach (var blocco in codici.Chunk(Blocco))
        {
            var crea = new JsonArray();
            var aggiorna = new JsonArray();
            var daCreare = new List<(CodiceCampagna Codice, string Testo)>();
            foreach (var c in blocco)
            {
                if (c.IdCouponWoo is not null) { aggiorna.Add(Coupon(c, null, l, k, Adesso)); continue; }
                var t = testo(c) ?? throw new DomainException("Codice completo non disponibile: recupera prima il CSV originale del lotto.");
                crea.Add(Coupon(c, t, l, k, Adesso));
                daCreare.Add((c, t));
            }
            var risposta = await woo.ScriviAsync(HttpMethod.Post, "coupons/batch", new JsonObject { ["create"] = crea, ["update"] = aggiorna });
            var creati = Elenco(risposta, "create");
            for (var i = 0; i < daCreare.Count; i++)
            {
                var (codice, t) = daCreare[i];
                var esito = i < creati.Count ? creati[i] : default;
                if (Id(esito) is { } id) { codice.CollegaCouponWoo(id, Adesso); continue; }
                if (CodiceErrore(esito) != "woocommerce_rest_coupon_code_already_exists")
                    throw new DomainException($"WooCommerce non ha creato il codice {codice.Etichetta}: {MessaggioErrore(esito)}");
                var trovati = await woo.TuttiAsync($"coupons?code={Uri.EscapeDataString(t)}");
                var esistente = trovati.Select(Id).FirstOrDefault(x => x is not null)
                                ?? throw new DomainException($"Il codice {codice.Etichetta} risulta già in WooCommerce ma non si trova.");
                codice.CollegaCouponWoo(esistente, Adesso);
                await woo.ScriviAsync(HttpMethod.Put, $"coupons/{esistente}", Coupon(codice, null, l, k, Adesso));
            }
            foreach (var e in Elenco(risposta, "update"))
                if (CodiceErrore(e) is not null) throw new DomainException($"WooCommerce non ha aggiornato un codice: {MessaggioErrore(e)}");
        }
    }

    /// <summary>Riporta su WooCommerce lo stato effettivo (attivo o no, scadenza, prodotti di prova) dei codici già collegati.</summary>
    public async Task AllineaAsync(Campagna k, IReadOnlyDictionary<Guid, LottoCodici> lotti, IEnumerable<CodiceCampagna> codici)
    {
        foreach (var blocco in codici.Where(c => c.IdCouponWoo is not null).Chunk(Blocco))
        {
            var aggiorna = new JsonArray(blocco.Select(c => (JsonNode)Coupon(c, null, lotti[c.LottoId], k, Adesso)).ToArray());
            var risposta = await woo.ScriviAsync(HttpMethod.Post, "coupons/batch", new JsonObject { ["update"] = aggiorna });
            foreach (var e in Elenco(risposta, "update"))
                if (CodiceErrore(e) is not null) throw new DomainException($"WooCommerce non ha aggiornato un codice: {MessaggioErrore(e)}");
        }
    }

    // ---------------------------------------------------------------- Utilizzi

    /// <summary>
    /// Prove e conversioni dagli ordini di WooCommerce dalla nascita della campagna. L'ordine che usa il codice è la prova:
    /// il regime viene dal prodotto di prova, la durata è di 6 mesi per il forfettario e 3 per gli altri, dalla data in cui
    /// l'ordine è stato completato o pagato. Un ordine successivo dello stesso cliente con un piano della campagna è la
    /// conversione. Restituisce quanti codici hanno un ordine.
    /// </summary>
    public async Task<int> AggiornaUtilizziAsync(Campagna k, IReadOnlyDictionary<Guid, LottoCodici> lotti, IReadOnlyList<CodiceCampagna> codici,
        CancellationToken ct = default) =>
        Applica(k, lotti, codici, await woo.TuttiAsync($"orders?after={Dal(k)}&dates_are_gmt=true&orderby=date&order=asc", ct));

    /// <summary>
    /// Gli ordini di un cliente dalla nascita della campagna (per un ordine arrivato dal webhook): per numero cliente,
    /// oppure, per chi ha ordinato senza account, cercando l'email e tenendo solo gli ordini con quella email.
    /// </summary>
    public async Task<List<JsonElement>> OrdiniClienteAsync(Campagna k, long cliente, string? email, CancellationToken ct = default)
    {
        var filtro = $"after={Dal(k)}&dates_are_gmt=true&orderby=date&order=asc";
        if (cliente > 0) return await woo.TuttiAsync($"orders?customer={cliente}&{filtro}", ct);
        if (string.IsNullOrWhiteSpace(email)) return [];
        return (await woo.TuttiAsync($"orders?search={Uri.EscapeDataString(email)}&{filtro}", ct))
            .Where(o => string.Equals(Email(o), email, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    /// <summary>
    /// Prove e conversioni dei <paramref name="codici"/> da questi ordini; un codice senza ordine tra questi resta com'era
    /// (si aggiorna solo la scadenza). I codici dell'ordine si riconoscono dall'impronta: vale anche per i vecchi codici di
    /// cui il portale non ha il testo. Una prova che diventa confermata chiede il tag "Revolut" del cliente.
    /// </summary>
    public int Applica(Campagna k, IReadOnlyDictionary<Guid, LottoCodici> lotti, IReadOnlyList<CodiceCampagna> codici, IEnumerable<JsonElement> tutti)
    {
        var ordini = tutti.OrderBy(o => Data(o, "date_created_gmt") ?? DateTime.MaxValue).ToList();
        var perImpronta = codici.ToDictionary(c => c.Impronta);
        var prova = new Dictionary<Guid, JsonElement>();
        foreach (var o in ordini)
            foreach (var codice in Codici(o))
                if (CodiciCampagna.Valido(codice) && perImpronta.TryGetValue(CodiciCampagna.Impronta(codice), out var c)
                    && (!prova.TryGetValue(c.Id, out var gia) || Falliti.Contains(Testo(gia, "status") ?? "")))
                    prova[c.Id] = o;

        var config = k.Configurazione;
        var annuali = config.ProdottiAnnuali.ToHashSet();
        var n = 0;
        foreach (var c in codici)
        {
            var l = lotti[c.LottoId];
            var scade = c.ScadenzaEffettiva(l) is { } s ? Formato(s) : null;
            if (!prova.TryGetValue(c.Id, out var o))
            {
                c.AggiornaUtilizzo(c.Utilizzo with { ScadeIl = scade }, Adesso);
                continue;
            }
            n++;
            var stato = Testo(o, "status") ?? "";
            var prodotti = Righe(o).ToList();
            var regime = prodotti.Contains(config.ProdottiProva.Forfettario) ? "forfettario"
                : prodotti.Contains(config.ProdottiProva.Semplificato) ? "semplificato"
                : prodotti.Contains(config.ProdottiProva.Ordinario) ? "ordinario" : null;
            var pagata = Pagati.Contains(stato);
            var inizio = c.Utilizzo.InizioProva
                         ?? (pagata ? Formato(Data(o, "date_completed_gmt") ?? Data(o, "date_paid_gmt") ?? Data(o, "date_created_gmt")) : null);
            var fine = c.Utilizzo.FineProva ?? (inizio is not null ? Formato(UtilizzoCodice.Data(inizio)!.Value.AddMonths(regime == "forfettario" ? 6 : 3)) : null);
            var billing = o.TryGetProperty("billing", out var b) && b.ValueKind == JsonValueKind.Object ? b : default;
            var nome = billing.ValueKind == JsonValueKind.Object ? Testo(billing, "first_name") ?? "" : "";
            var cognome = billing.ValueKind == JsonValueKind.Object ? Testo(billing, "last_name") ?? "" : "";
            var email = billing.ValueKind == JsonValueKind.Object ? Testo(billing, "email") ?? "" : "";
            var cliente = Lungo(o, "customer_id");
            // La richiesta la portava l'ordine (plugin); senza PHP viene dal questionario della landing.
            var richiesta = Meta(o, "_consulens_revolut_request") ?? c.RichiestaQuestionario ?? "";

            // Conversione: un ordine successivo dello stesso cliente con un piano della campagna, non fallito.
            var creata = Data(o, "date_created_gmt");
            var piano = ordini.FirstOrDefault(x => Lungo(x, "id") != Lungo(o, "id") && Data(x, "date_created_gmt") > creata
                && !Falliti.Contains(Testo(x, "status") ?? "") && Righe(x).Any(annuali.Contains)
                && (cliente > 0 ? Lungo(x, "customer_id") == cliente
                    : email.Length > 0 && x.TryGetProperty("billing", out var bx) && string.Equals(Testo(bx, "email"), email, StringComparison.OrdinalIgnoreCase)));
            var statoPiano = piano.ValueKind == JsonValueKind.Object ? Testo(piano, "status") : null;

            c.AggiornaUtilizzoNativo(c.Utilizzo with
            {
                OrdineProvaId = Lungo(o, "id"), ClienteId = cliente, ClienteNome = $"{nome} {cognome}".Trim(), ClienteNomeProprio = nome,
                ClienteCognome = cognome, ClienteEmail = email, Regime = regime, ProvaPagata = pagata,
                AperturaInclusa = richiesta == CodiceCampagna.RichiestaApertura, TipoRichiesta = richiesta, InizioProva = inizio, FineProva = fine,
                AperturaPagata = false, OrdinePianoId = piano.ValueKind == JsonValueKind.Object ? Lungo(piano, "id") : 0,
                PianoPagato = statoPiano is not null && Pagati.Contains(statoPiano), StatoOrdineProva = stato, StatoOrdinePiano = statoPiano,
                TotaleProva = Testo(o, "total"), TotalePiano = piano.ValueKind == JsonValueKind.Object ? Testo(piano, "total") : null, ScadeIl = scade,
            }, Adesso);
        }
        return n;
    }

    /// <summary>Avvio manuale della prova di un codice già usato (pulsante "Attiva prova"): da adesso, con la durata del regime.</summary>
    public static UtilizzoCodice AvviaProva(UtilizzoCodice u, DateTime adesso) => u with
    {
        InizioProva = Formato(adesso), FineProva = Formato(adesso.AddMonths(u.Regime == "forfettario" ? 6 : 3)),
    };

    // ---------------------------------------------------------------- Lettura del JSON

    /// <summary>Scadenza per WooCommerce: istante UTC esplicito, oppure testo vuoto per nessuna scadenza.</summary>
    public static string Scadenza(DateTime? d) => d?.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) ?? "";

    /// <summary>Gli ordini interessanti partono dal giorno prima della nascita della campagna.</summary>
    private static string Dal(Campagna k) => k.CreatoIl.AddDays(-1).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    /// <summary>L'email di fatturazione di un ordine.</summary>
    internal static string? Email(JsonElement o) =>
        o.TryGetProperty("billing", out var b) && b.ValueKind == JsonValueKind.Object ? Testo(b, "email") : null;

    private static string Formato(DateTime d) => d.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);

    private static string? Formato(DateTime? d) => d is { } x ? Formato(x) : null;

    internal static IEnumerable<string> Codici(JsonElement o) =>
        o.TryGetProperty("coupon_lines", out var c) && c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray().Select(x => (Testo(x, "code") ?? "").Trim()).Where(x => x.Length > 0)
            : [];

    internal static IEnumerable<int> Righe(JsonElement o) =>
        o.TryGetProperty("line_items", out var r) && r.ValueKind == JsonValueKind.Array
            ? r.EnumerateArray().SelectMany(x => new[] { (int)Lungo(x, "product_id"), (int)Lungo(x, "variation_id") }).Where(x => x > 0)
            : [];

    private static string? Meta(JsonElement o, string chiave) =>
        o.TryGetProperty("meta_data", out var m) && m.ValueKind == JsonValueKind.Array
            ? m.EnumerateArray().Where(x => Testo(x, "key") == chiave).Select(x => Testo(x, "value")).FirstOrDefault()
            : null;

    private static List<JsonElement> Elenco(JsonElement r, string nome) =>
        r.ValueKind == JsonValueKind.Object && r.TryGetProperty(nome, out var e) && e.ValueKind == JsonValueKind.Array ? e.EnumerateArray().ToList() : [];

    private static long? Id(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && !e.TryGetProperty("error", out _) && Lungo(e, "id") is > 0 and var id ? id : null;

    private static string? CodiceErrore(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object ? Testo(err, "code") ?? "errore" : null;

    private static string MessaggioErrore(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.Object
            ? Testo(err, "message") ?? "errore sconosciuto" : "risposta mancante";

    private static string? Testo(JsonElement e, string nome) => LetturaVendite.Testo(e, nome);

    internal static long Lungo(JsonElement e, string nome) =>
        long.TryParse(Testo(e, nome), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0;

    private static DateTime? Data(JsonElement e, string nome) =>
        Testo(e, nome) is { Length: > 0 } t && DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d)
            ? d : null;
}
