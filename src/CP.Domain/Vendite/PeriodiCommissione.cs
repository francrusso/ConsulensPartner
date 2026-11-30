using System.Globalization;
using CP.Domain.Common;

namespace CP.Domain.Vendite;

/// <summary>La fase di una riga: prima annualità o rinnovo, e da cosa è stata decisa.</summary>
public sealed record FaseRiga(FaseCommissione Fase, string Fonte, string? InizioIl = null, string? PeriodoIl = null);

/// <summary>
/// Prima annualità o rinnovo, come <c>commission-period.ts</c> del vecchio portale. Con la decorrenza dell'abbonamento
/// conta l'anniversario: le rate mensili e trimestrali del primo anno sono tutte della prima annualità (il 29/02 ha
/// l'anniversario il 28/02). Senza decorrenza decide il tipo d'ordine, ma per una rata mensile o trimestrale ricorrente
/// non si tira a indovinare: errore.
/// </summary>
public static class PeriodiCommissione
{
    public const string FonteAnniversario = "subscription_anniversary";
    public const string FonteTipoOrdine = "order_type";

    private static readonly string[] Formati = ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.fff'Z'"];

    public static FaseRiga Fase(int prodottoId, int varianteId, decimal? mesiFatturazione, bool ricorrente, IReadOnlyList<PeriodoCommissione> periodi)
    {
        var uguali = periodi.Where(p => p.ProdottoId == prodottoId && p.VarianteId == varianteId).ToList();
        if (uguali.Count > 1) throw new DomainException("Decorrenza abbonamento ambigua: verificare le commissioni dell'ordine.");
        if (uguali.Count == 1)
        {
            var p = uguali[0];
            if (Data(p.InizioIl) is not { } inizio || Data(p.PeriodoIl) is not { } periodo || periodo < inizio || p.Mesi is not (1 or 3 or 12))
                throw new DomainException("Periodo abbonamento non valido: verificare le commissioni dell'ordine.");
            var fase = periodo < Anniversario(inizio) ? FaseCommissione.Iniziale : FaseCommissione.Rinnovo;
            return new FaseRiga(fase, FonteAnniversario, Iso(inizio), Iso(periodo));
        }
        if (ricorrente && mesiFatturazione is 1 or 3)
            throw new DomainException("Decorrenza mancante per rata mensile/trimestrale: aggiornare il connettore e verificare l'ordine.");
        return new FaseRiga(ricorrente ? FaseCommissione.Rinnovo : FaseCommissione.Iniziale, FonteTipoOrdine);
    }

    /// <summary>Un anno dopo, stesso giorno e ora; se il giorno non esiste (29/02) l'ultimo del mese.</summary>
    public static DateTime Anniversario(DateTime inizio)
    {
        var anno = inizio.Year + 1;
        var giorno = Math.Min(inizio.Day, DateTime.DaysInMonth(anno, inizio.Month));
        return new DateTime(anno, inizio.Month, giorno, 0, 0, 0, DateTimeKind.Utc).Add(inizio.TimeOfDay);
    }

    /// <summary>La fase di più righe: la stessa per tutte, oppure mista.</summary>
    public static FaseCommissione Complessiva(IEnumerable<FaseCommissione> fasi)
    {
        var distinte = fasi.Distinct().ToList();
        return distinte.Count == 1 ? distinte[0] : FaseCommissione.Mista;
    }

    /// <summary>Solo date UTC complete e reali (<c>2025-02-31</c> no), come il controllo del vecchio portale.</summary>
    private static DateTime? Data(string valore) =>
        DateTime.TryParseExact(valore, Formati, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d)
            ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null;

    private static string Iso(DateTime d) => d.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

/// <summary>
/// Pagamenti mensili (<c>monthly-payment-policy.ts</c>): dal giorno 10, ora italiana, sono pagabili le competenze dei mesi
/// precedenti. Il 10 ottobre si pagano settembre e prima; ottobre non prima del 10 novembre.
/// </summary>
public static class PagamentiMensili
{
    private static readonly TimeZoneInfo Roma = FusoRoma();

    /// <summary>Il mese da cui in poi non si paga ancora (formato <c>yyyy-MM</c>) e la sua scadenza del giorno 10.</summary>
    public static (string Mese, string Scadenza) Finestra(DateTime adessoUtc)
    {
        var locale = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(adessoUtc, DateTimeKind.Utc), Roma);
        var primo = new DateTime(locale.Year, locale.Month, 1).AddMonths(locale.Day < 10 ? -1 : 0);
        var mese = primo.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        return (mese, $"{mese}-10");
    }

    /// <summary>La data (ora italiana) cade in un mese precedente a <paramref name="mese"/>.</summary>
    public static bool PrimaDelMese(DateTime dataUtc, string mese)
    {
        var locale = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(dataUtc, DateTimeKind.Utc), Roma);
        return string.CompareOrdinal(locale.ToString("yyyy-MM", CultureInfo.InvariantCulture), mese) < 0;
    }

    private static TimeZoneInfo FusoRoma()
    {
        foreach (var id in new[] { "Europe/Rome", "W. Europe Standard Time" })
            if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var tz)) return tz;
        throw new InvalidOperationException("Fuso orario di Roma non disponibile sul server.");
    }
}
