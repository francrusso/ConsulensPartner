using Microsoft.Extensions.Options;
using Stripe;

namespace CP.Infrastructure.Pagamenti;

/// <summary>Connessione a Stripe (sezione "Stripe"): chiave segreta e segreto del webhook, negli user-secrets o nelle variabili d'ambiente.</summary>
public sealed class OpzioniStripe
{
    public string? ChiaveSegreta { get; set; }
    public string? SegretoWebhook { get; set; }

    public bool Configurato => !string.IsNullOrWhiteSpace(ChiaveSegreta);
}

/// <summary>Codice promozionale Stripe da creare: un coupon Stripe e il codice che il cliente inserisce.</summary>
public sealed record PromozioneStripe(
    string Codice, bool Percentuale, decimal Valore, string Valuta, bool Ripetuta, int? MesiRipetizione, DateTime? ScadeIl,
    int? UtilizziMassimi, IReadOnlyList<string> Prodotti, IReadOnlyDictionary<string, string> Metadata);

public sealed record EsitoPromozione(string IdCoupon, string IdCodicePromozionale, PromotionCode CodicePromozionale);

public sealed class ErroreStripe(string messaggio, Exception? causa = null) : Exception(messaggio, causa);

public interface IClienteStripe
{
    bool Configurato { get; }
    Task<IReadOnlyList<PromotionCode>> CodiciPromozionaliAttiviAsync(CancellationToken ct = default);
    Task<EsitoPromozione> CreaPromozioneAsync(PromozioneStripe p, CancellationToken ct = default);
    /// <summary>
    /// Stripe non permette di cambiare lo sconto di un codice: si crea un coupon nuovo, si disattiva il codice vecchio e se ne
    /// crea uno nuovo con lo stesso testo. Se l'ultimo passo fallisce, il codice vecchio torna attivo.
    /// </summary>
    Task<EsitoPromozione> SostituisciPromozioneAsync(string idCodiceVecchio, PromozioneStripe p, CancellationToken ct = default);
    Task DisattivaPromozioneAsync(string idCodicePromozionale, CancellationToken ct = default);
    /// <summary>Verifica della connessione: codici promozionali attivi (almeno uno?) e valute del saldo.</summary>
    Task<string> RiepilogoAsync(CancellationToken ct = default);
}

/// <summary>Le stesse chiamate di <c>lib/integrations/stripe.ts</c> del vecchio portale, con la libreria ufficiale.</summary>
internal sealed class ClienteStripe(IOptions<OpzioniStripe> opzioni, HttpClient http) : IClienteStripe
{
    private IStripeClient? _client;

    public bool Configurato => opzioni.Value.Configurato;

    private IStripeClient Client => _client ??= Configurato
        ? new StripeClient(opzioni.Value.ChiaveSegreta, httpClient: new SystemNetHttpClient(http, maxNetworkRetries: 2))
        : throw new ErroreStripe("Stripe non è configurato.");

    public async Task<IReadOnlyList<PromotionCode>> CodiciPromozionaliAttiviAsync(CancellationToken ct = default) =>
        await Chiama(async () =>
        {
            var codici = new List<PromotionCode>();
            var opzioniElenco = new PromotionCodeListOptions { Active = true, Limit = 100, Expand = ["data.promotion.coupon"] };
            await foreach (var c in new PromotionCodeService(Client).ListAutoPagingAsync(opzioniElenco, cancellationToken: ct)) codici.Add(c);
            return codici;
        });

    public Task<EsitoPromozione> CreaPromozioneAsync(PromozioneStripe p, CancellationToken ct = default) => Chiama(async () =>
    {
        var coupon = await new CouponService(Client).CreateAsync(Coupon(p), cancellationToken: ct);
        var codice = await new PromotionCodeService(Client).CreateAsync(Codice(p, coupon.Id), cancellationToken: ct);
        return new EsitoPromozione(coupon.Id, codice.Id, codice);
    });

    public Task<EsitoPromozione> SostituisciPromozioneAsync(string idCodiceVecchio, PromozioneStripe p, CancellationToken ct = default) => Chiama(async () =>
    {
        var codici = new PromotionCodeService(Client);
        var coupon = await new CouponService(Client).CreateAsync(Coupon(p), cancellationToken: ct);
        await codici.UpdateAsync(idCodiceVecchio, new PromotionCodeUpdateOptions { Active = false }, cancellationToken: ct);
        try
        {
            var codice = await codici.CreateAsync(Codice(p, coupon.Id), cancellationToken: ct);
            return new EsitoPromozione(coupon.Id, codice.Id, codice);
        }
        catch (StripeException)
        {
            try { await codici.UpdateAsync(idCodiceVecchio, new PromotionCodeUpdateOptions { Active = true }, cancellationToken: CancellationToken.None); } catch (StripeException) { }
            try { await new CouponService(Client).DeleteAsync(coupon.Id, cancellationToken: CancellationToken.None); } catch (StripeException) { }
            throw;
        }
    });

    public Task DisattivaPromozioneAsync(string idCodicePromozionale, CancellationToken ct = default) => Chiama(async () =>
        await new PromotionCodeService(Client).UpdateAsync(idCodicePromozionale, new PromotionCodeUpdateOptions { Active = false }, cancellationToken: ct));

    public Task<string> RiepilogoAsync(CancellationToken ct = default) => Chiama(async () =>
    {
        var codici = await new PromotionCodeService(Client).ListAsync(new PromotionCodeListOptions { Active = true, Limit = 1 }, cancellationToken: ct);
        var saldo = await new BalanceService(Client).GetAsync(cancellationToken: ct);
        var valute = string.Join(", ", saldo.Available.Select(a => a.Currency.ToUpperInvariant()).Distinct());
        return $"{(codici.Data.Count > 0 ? "codici promozionali attivi presenti" : "nessun codice promozionale attivo")}; valute del saldo: {(valute.Length > 0 ? valute : "—")}";
    });

    private static CouponCreateOptions Coupon(PromozioneStripe p) => new()
    {
        Name = p.Codice,
        PercentOff = p.Percentuale ? p.Valore : null,
        AmountOff = p.Percentuale ? null : (long)Math.Round(p.Valore * 100),
        Currency = p.Percentuale ? null : p.Valuta.ToLowerInvariant(),
        Duration = p.Ripetuta ? "repeating" : "once",
        DurationInMonths = p.Ripetuta ? p.MesiRipetizione : null,
        AppliesTo = p.Prodotti.Count > 0 ? new CouponAppliesToOptions { Products = [.. p.Prodotti] } : null,
        Metadata = p.Metadata.ToDictionary(),
    };

    private static PromotionCodeCreateOptions Codice(PromozioneStripe p, string idCoupon) => new()
    {
        Code = p.Codice,
        Promotion = new PromotionCodePromotionOptions { Type = "coupon", Coupon = idCoupon },
        ExpiresAt = p.ScadeIl,
        MaxRedemptions = p.UtilizziMassimi,
        Metadata = p.Metadata.ToDictionary(),
        Expand = ["promotion.coupon"],
    };

    private static async Task<T> Chiama<T>(Func<Task<T>> chiamata)
    {
        try { return await chiamata(); }
        catch (StripeException ex) { throw new ErroreStripe($"Stripe: {ex.StripeError?.Message ?? ex.Message}", ex); }
        catch (HttpRequestException ex) { throw new ErroreStripe("Stripe non raggiungibile.", ex); }
    }
}
