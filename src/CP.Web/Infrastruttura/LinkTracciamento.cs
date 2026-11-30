using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Infrastructure.Persistence;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Sezione "Link": dove portano i link di tracciamento, per chiave (<c>/l/mario-rossi/prezzi</c> → "prezzi"). Senza
/// configurazione: la home e la pagina /prezzi/ del negozio (<c>WooCommerce:Url</c>).
/// </summary>
public sealed class OpzioniLink
{
    public Dictionary<string, string> Destinazioni { get; set; } = [];
}

/// <summary>
/// I link di tracciamento dei collaboratori, al posto di quelli del vecchio CCM (<c>consulens.online/go/…</c>, decisione
/// del 30/11/2026). Il portale conta il clic e porta al negozio con i parametri UTM del collaboratore: l'attribuzione
/// degli ordini nativa di WooCommerce li registra sull'ordine e il portale, leggendoli, attribuisce l'ordine senza coupon
/// partner come se avesse il coupon del collaboratore (scelta dell'utente).
/// </summary>
public sealed class LinkTracciamento(AppDbContext db, IOptions<OpzioniLink> opzioni, IConfiguration config, TimeProvider orologio)
{
    public const string FonteUtm = "consulens-partner";
    public const string MezzoUtm = "link";
    public const string Principale = "home";

    /// <summary>Le destinazioni valide: quelle configurate, altrimenti home e prezzi del negozio.</summary>
    public IReadOnlyDictionary<string, string> Destinazioni
    {
        get
        {
            var configurate = opzioni.Value.Destinazioni.Where(d => d.Key.Length is > 0 and <= ClicLink.LunghezzaDestinazione && IndirizzoValido(d.Value))
                .ToDictionary(d => d.Key.Trim().ToLowerInvariant(), d => d.Value.Trim());
            if (configurate.Count > 0) return configurate;
            if (!Uri.TryCreate(config["WooCommerce:Url"], UriKind.Absolute, out var negozio)) return new Dictionary<string, string>();
            var radice = negozio.GetLeftPart(UriPartial.Path).TrimEnd('/');
            return new Dictionary<string, string> { [Principale] = $"{radice}/", ["prezzi"] = $"{radice}/prezzi/" };
        }
    }

    private static bool IndirizzoValido(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || (u.Scheme == Uri.UriSchemeHttp && u.IsLoopback));

    /// <summary>
    /// Il clic su un link: dove andare (con i parametri UTM) e, se il collaboratore esiste ed è attivo, il conteggio del
    /// giorno. Uno slug sconosciuto porta alla home del negozio senza contare; una destinazione sconosciuta alla home.
    /// </summary>
    public async Task<string?> ClicAsync(string? slug, string? destinazione, CancellationToken ct = default)
    {
        var destinazioni = Destinazioni;
        var chiave = (destinazione ?? Principale).Trim().ToLowerInvariant();
        if (!destinazioni.ContainsKey(chiave)) chiave = Principale;
        if (!destinazioni.TryGetValue(chiave, out var url)) url = destinazioni.Values.FirstOrDefault();
        if (url is null) return null;
        var s = (slug ?? "").Trim().ToLowerInvariant();
        var c = s.Length is 0 or > Collaboratore.LunghezzaSlug ? null
            : await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(x => x.SlugTracciamento == s && x.Attivo, ct);
        if (c is null) return url;
        await ContaAsync(c.Id, chiave, ct);
        return QueryHelpers.AddQueryString(url, new Dictionary<string, string?>
        {
            ["utm_source"] = FonteUtm, ["utm_medium"] = MezzoUtm, ["utm_campaign"] = c.SlugTracciamento, ["utm_content"] = chiave,
        });
    }

    /// <summary>Un clic in più nel contatore del giorno (una riga per collaboratore, destinazione e giorno).</summary>
    private async Task ContaAsync(Guid collaboratore, string destinazione, CancellationToken ct)
    {
        var oggi = orologio.GetUtcNow().UtcDateTime.Date;
        for (var tentativo = 0; tentativo < 2; tentativo++)
        {
            if (await db.ClicLink.Where(x => x.CollaboratoreId == collaboratore && x.Destinazione == destinazione && x.Giorno == oggi)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Clic, x => x.Clic + 1), ct) > 0)
                return;
            db.ClicLink.Add(new ClicLink(collaboratore, destinazione, oggi));
            try { await db.SaveChangesAsync(ct); return; }
            catch (DbUpdateException) { db.ChangeTracker.Clear(); } // un altro clic ha creato la riga nello stesso istante
        }
    }

    /// <summary>I clic degli ultimi <paramref name="giorni"/> giorni, per destinazione.</summary>
    public async Task<Dictionary<string, int>> ClicRecentiAsync(Guid collaboratore, int giorni = 30, CancellationToken ct = default)
    {
        var dal = orologio.GetUtcNow().UtcDateTime.Date.AddDays(-(giorni - 1));
        return await db.ClicLink.AsNoTracking().Where(x => x.CollaboratoreId == collaboratore && x.Giorno >= dal)
            .GroupBy(x => x.Destinazione).Select(g => new { g.Key, N = g.Sum(x => x.Clic) }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
    }

    /// <summary>
    /// Lo slug del collaboratore da cui è arrivato l'ordine, dall'attribuzione nativa di WooCommerce (meta
    /// <c>_wc_order_attribution_utm_*</c>): solo se la fonte è un nostro link.
    /// </summary>
    public static string? SlugDaOrdine(System.Text.Json.JsonElement ordine)
    {
        if (!ordine.TryGetProperty("meta_data", out var meta) || meta.ValueKind != System.Text.Json.JsonValueKind.Array) return null;
        string? Meta(string chiave) => meta.EnumerateArray().Where(m => LetturaVendite.Testo(m, "key") == chiave)
            .Select(m => LetturaVendite.Testo(m, "value")).FirstOrDefault();
        return string.Equals(Meta("_wc_order_attribution_utm_source"), FonteUtm, StringComparison.OrdinalIgnoreCase)
               && Meta("_wc_order_attribution_utm_campaign")?.Trim().ToLowerInvariant() is { Length: > 0 and <= Collaboratore.LunghezzaSlug } slug
            ? slug : null;
    }

    /// <summary>
    /// Il coupon con cui vale un ordine arrivato dal link di un collaboratore: quello scelto nella sua scheda, altrimenti il
    /// suo unico coupon attivo per i clienti. Se non si può decidere, l'ordine non si attribuisce a caso: errore.
    /// </summary>
    public static async Task<Coupon?> CouponAsync(AppDbContext db, string slug, CancellationToken ct = default)
    {
        var s = slug.Trim().ToLowerInvariant();
        if (await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.SlugTracciamento == s, ct) is not { } c) return null;
        if (c.CouponLinkId is { } scelto)
            return await db.Coupon.FirstOrDefaultAsync(k => k.Id == scelto && k.ProprietarioId == c.Id, ct)
                ?? throw new DomainException($"Il coupon del link di {c.Nome} non è più suo: sceglilo di nuovo nella sua scheda.");
        var clienti = await db.Coupon.Where(k => k.ProprietarioId == c.Id && k.Affiliato && k.Attivo && k.Tipo == TipoCoupon.Cliente).ToListAsync(ct);
        return clienti.Count == 1 ? clienti[0]
            : throw new DomainException($"Ordine dal link di {c.Nome}: {(clienti.Count == 0 ? "non ha coupon per i clienti" : "ha più coupon per i clienti")}, scegli il coupon del link nella sua scheda e riprova l'evento.");
    }
}
