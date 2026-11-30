using CP.Web.Infrastruttura;

namespace CP.Tests.Web;

/// <summary>Il periodo pagato da un rinnovo, senza il connettore che lo annotava sull'ordine (fase 10c).</summary>
public sealed class AbbonamentiWooTests
{
    private static DateTime Utc(string s) => DateTime.SpecifyKind(DateTime.Parse(s, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);

    [Theory]
    // Mensile: il rinnovo creato alla scadenza, o poco dopo, è quella scadenza.
    [InlineData("2026-01-15T10:00:00", "2026-12-15T10:00:20", 1, "2026-12-15T10:00:00")]
    [InlineData("2026-01-15T10:00:00", "2027-01-15T10:03:00", 1, "2027-01-15T10:00:00")]
    // Rinnovo anticipato di qualche giorno dal cliente: è comunque la scadenza successiva.
    [InlineData("2026-01-15T10:00:00", "2027-01-11T08:00:00", 1, "2027-01-15T10:00:00")]
    // Fine mese: dal 31 gennaio, il rinnovo di febbraio cade l'ultimo giorno del mese.
    [InlineData("2026-01-31T10:00:00", "2026-02-28T10:00:05", 1, "2026-02-28T10:00:00")]
    // Trimestrale e annuale.
    [InlineData("2026-01-15T10:00:00", "2026-10-15T10:00:30", 3, "2026-10-15T10:00:00")]
    [InlineData("2026-01-15T10:00:00", "2027-01-15T10:00:30", 12, "2027-01-15T10:00:00")]
    // Un rinnovo creato subito dopo l'inizio vale comunque almeno un periodo.
    [InlineData("2026-01-15T10:00:00", "2026-01-20T10:00:00", 1, "2026-02-15T10:00:00")]
    public void La_scadenza_del_rinnovo_e_la_piu_vicina_del_calendario(string inizio, string creato, int mesi, string atteso) =>
        Assert.Equal(Utc(atteso), AbbonamentiWoo.Scadenza(Utc(inizio), Utc(creato), mesi));

    [Fact]
    public void Senza_date_non_si_tira_a_indovinare() => Assert.Null(AbbonamentiWoo.Scadenza(null, DateTime.UtcNow, 1));
}
