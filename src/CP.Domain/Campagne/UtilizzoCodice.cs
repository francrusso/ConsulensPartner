using System.Globalization;
using System.Text.Json;

namespace CP.Domain.Campagne;

/// <summary>
/// Cosa è successo a un codice secondo WooCommerce (<c>cpc_snapshot</c> del plugin): ordine di prova, cliente, date della
/// prova e piano acquistato dopo. È una lettura: la verità resta nel plugin. I crediti dell'apertura P.IVA che il plugin
/// riporta ancora non si leggono più: con l'accordo attuale non esistono (decisione 7 del piano).
/// Le date della prova sono testo UTC <c>aaaa-mm-gg hh:mm:ss</c>, come le scrive il plugin.
/// </summary>
public sealed record UtilizzoCodice(
    bool Revocato, long OrdineProvaId, long ClienteId, string ClienteNome, string ClienteNomeProprio, string ClienteCognome, string ClienteEmail,
    string? Regime, bool ProvaPagata, bool AperturaInclusa, string TipoRichiesta, string? InizioProva, string? FineProva, bool AperturaPagata,
    long OrdinePianoId, bool PianoPagato, string? StatoOrdineProva, string? StatoOrdinePiano, string? TotaleProva, string? TotalePiano, string? ScadeIl)
{
    public static readonly UtilizzoCodice Vuoto = new(false, 0, 0, "", "", "", "", null, false, false, "", null, null, false, 0, false, null, null,
        null, null, null);

    /// <summary>Lettura difensiva della fotografia del plugin: i campi mancanti o di tipo sbagliato valgono vuoto o zero.</summary>
    public static UtilizzoCodice Da(JsonElement e) => new(
        Vero(e, "revoked"), Lungo(e, "trialOrderId"), Lungo(e, "customerId"), Testo(e, "customerName") ?? "", Testo(e, "customerFirstName") ?? "",
        Testo(e, "customerLastName") ?? "", Testo(e, "customerEmail") ?? "", Testo(e, "trialRegime"), Vero(e, "trialPaid"), Vero(e, "openingIncluded"),
        Testo(e, "requestType") ?? "", Testo(e, "trialStart"), Testo(e, "trialEnd"), Vero(e, "openingPaid"), Lungo(e, "annualOrderId"),
        Vero(e, "annualPaid"), Testo(e, "trialOrderStatus"), Testo(e, "annualOrderStatus"), Testo(e, "trialTotal"), Testo(e, "annualTotal"),
        Testo(e, "expiresAt"));

    /// <summary>Usato: c'è un ordine di prova, anche se non ancora pagato.</summary>
    public bool Usato => OrdineProvaId > 0;

    /// <summary>
    /// Prova confermata: avviata, con l'ordine pagato e non rimborsato, e l'email del cliente. È il momento del tag "Revolut"
    /// (<c>cpc_tag_source</c> del plugin).
    /// </summary>
    public bool ProvaConfermata => Usato && ProvaPagata && !string.IsNullOrEmpty(InizioProva) && StatoOrdineProva != "refunded" && ClienteEmail.Contains('@');

    /// <summary>Acquisto confermato (per l'esportazione): prova pagata, oppure ordine in lavorazione o completato.</summary>
    public bool AcquistoConfermato => Usato && (ProvaPagata || StatoOrdineProva is "processing" or "completed");

    /// <summary>Lo stato del codice come nel vecchio portale (<c>codeStatus</c>).</summary>
    public string Stato(DateTime adessoUtc)
    {
        if (Revocato) return "Revocato";
        if (StatoOrdineProva == "refunded" || StatoOrdinePiano == "refunded") return "Rimborsato";
        if (PianoPagato) return "Convertito";
        if (Data(FineProva) is { } fine && fine <= adessoUtc) return "Prova terminata";
        if (!string.IsNullOrEmpty(InizioProva)) return "Prova attivata";
        if (Usato) return "Richiesto";
        if (Data(ScadeIl) is { } scade && scade <= adessoUtc) return "Scaduto";
        return "Disponibile";
    }

    /// <summary>Date del plugin (<c>aaaa-mm-gg hh:mm:ss</c> UTC, o ISO) come UTC.</summary>
    public static DateTime? Data(string? valore) =>
        !string.IsNullOrWhiteSpace(valore) && DateTime.TryParse(valore.Replace(' ', 'T'), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var d) ? d : null;

    public static string NomeRegime(string? regime) => regime switch
    {
        "forfettario" => "Forfettario",
        "semplificato" => "Semplificato",
        "ordinario" => "Ordinario",
        _ => "—",
    };

    private static string? Testo(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;

    private static long Lungo(JsonElement e, string nome) =>
        long.TryParse(Testo(e, nome), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : 0;

    private static bool Vero(JsonElement e, string nome) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(nome, out var v) && (v.ValueKind == JsonValueKind.True
            || (v.ValueKind == JsonValueKind.Number && v.GetRawText() != "0") || (v.ValueKind == JsonValueKind.String && v.GetString() is "1" or "true"));
}
