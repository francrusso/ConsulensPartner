using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CP.Domain.Catalogo;

/// <summary>Servizio Consulens a cui appartiene un prodotto WooCommerce (es. "Tenuta contabile forfettaria").</summary>
public sealed record Servizio(string Chiave, string Nome, string Categoria, IReadOnlyList<string> AliasContratti);

/// <summary>
/// Riconosce il servizio dal nome del prodotto WooCommerce, con le stesse regole del vecchio portale
/// (<c>lib/integrations/service-catalog.ts</c>): servizi noti per nome, altrimenti una categoria di ripiego.
/// Serve a raggruppare le righe delle regole economiche e, più avanti, all'analisi dei contratti.
/// </summary>
public static partial class ServiziCatalogo
{
    private sealed record Definizione(Servizio Servizio, Func<string, bool> Corrisponde);

    private static readonly Definizione[] Definizioni =
    [
        new(new("tenuta-contabile-forfettaria", "Tenuta contabile forfettaria", "Tenuta contabile",
            ["tenuta contabile forfettaria", "regime forfettario", "contabilita forfettaria"]), n => n.StartsWith("regime forfettario", StringComparison.Ordinal)),
        new(new("tenuta-contabile-semplificata", "Tenuta contabile semplificata", "Tenuta contabile",
            ["tenuta contabile semplificata", "regime semplificato", "contabilita semplificata"]), n => n.StartsWith("regime semplificato", StringComparison.Ordinal)),
        new(new("tenuta-contabile-ordinaria", "Tenuta contabile ordinaria", "Tenuta contabile",
            ["tenuta contabile ordinaria", "regime ordinario", "contabilita ordinaria"]), n => n.StartsWith("regime ordinario", StringComparison.Ordinal)),
        new(new("apertura-partita-iva", "Apertura partita IVA", "Servizi Plus",
            ["apertura partita iva", "apertura partita iva sola"]), n => n.Contains("apertura partita iva")),
        new(new("iscrizione-camera-commercio", "Iscrizione Camera di Commercio", "Servizi Plus",
            ["iscrizione in cciaa", "iscrizione cciaa", "iscrizione camera di commercio"]),
            n => (n.Contains("iscrizione camera di commercio") || n.Contains("iscrizione in cciaa")) && !n.Contains("pacchetto")),
        new(new("modifiche-cancellazioni-camera-commercio", "Modifiche e cancellazioni Camera di Commercio", "Servizi Plus",
            ["modifiche e cancellazioni cciaa", "modifica e cancellazione cciaa", "variazioni camera di commercio", "pratiche variazioni cciaa"]),
            n => (n.Contains("cciaa") || n.Contains("camera di commercio")) && new[] { "variaz", "modific", "cancell", "comunicazione pec" }.Any(n.Contains)),
        new(new("dichiarazione-redditi-persone-fisiche-semplificato", "Dichiarazione redditi persone fisiche - semplificato", "Servizi Plus",
            ["dichiarazione redditi persone fisiche regime semplificato", "dichiarazione dei redditi pf semplificato"]),
            n => n.Contains("dichiarazione") && n.Contains("redditi") && n.Contains("semplificat")),
        new(new("dichiarazione-redditi-persone-fisiche", "Dichiarazione redditi persone fisiche", "Servizi Plus",
            ["dichiarazione redditi persone fisiche", "dichiarazione dei redditi pf"]),
            n => n.Contains("dichiarazione") && n.Contains("redditi") && !n.Contains("semplificat") && !n.Contains("societa") && !n.Contains("socio sas")),
        new(new("variazione-cessazione-agenzia-entrate", "Variazione o cessazione Agenzia delle Entrate", "Servizi Plus",
            ["variazione cessazione ade", "variazione agenzia delle entrate", "cessazione partita iva"]),
            n => (n.Contains("cessazione partita iva") || n.Contains("chiusura partita iva") || n.Contains("agenzia delle entrate"))
                 && !n.Contains("cciaa") && !n.Contains("camera di commercio")),
        new(new("scia-ecommerce", "SCIA e-commerce", "Servizi Plus", ["scia e commerce", "scia ecommerce"]),
            n => n.Contains("scia") && (n.Contains("commerce") || n.Contains("inizio attivita"))),
        new(new("deposito-bilancio", "Deposito bilancio", "Servizi Plus", ["deposito bilancio"]),
            n => n.Contains("deposito bilancio") && !n.Contains("spese")),
    ];

    public static IEnumerable<Servizio> Noti => Definizioni.Select(d => d.Servizio);

    public static Servizio Classifica(string nomeProdotto)
    {
        var normalizzato = Normalizza(nomeProdotto);
        if (Definizioni.FirstOrDefault(d => d.Corrisponde(normalizzato)) is { } d) return d.Servizio;
        var chiave = "woo-" + (normalizzato.Replace(' ', '-') is { Length: > 0 } c ? c[..Math.Min(100, c.Length)] : "servizio");
        return new Servizio(chiave, nomeProdotto.Trim(), CategoriaDiRipiego(normalizzato), [normalizzato]);
    }

    /// <summary>Senza accenti, minuscolo, senza parti tra parentesi quadre né anni, solo lettere e cifre separate da spazi.</summary>
    public static string Normalizza(string valore)
    {
        var senzaAccenti = new StringBuilder();
        foreach (var c in valore.Normalize(NormalizationForm.FormD))
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) senzaAccenti.Append(c);
        var t = senzaAccenti.ToString().ToLowerInvariant();
        t = TraQuadre().Replace(t, " ");
        t = Anno().Replace(t, " ");
        t = NonAlfanumerici().Replace(t, " ");
        return Spazi().Replace(t.Trim(), " ");
    }

    private static string CategoriaDiRipiego(string n)
    {
        if (n.Contains("cciaa") || n.Contains("camera di commercio") || n.Contains("scia") || n.Contains("camerale")) return "Camera di Commercio";
        if (n.Contains("inps") || n.Contains("inail") || n.Contains("enpals")) return "Previdenza";
        if (n.Contains("dichiarazione") || n.Contains("f24") || n.Contains("iva") || n.Contains("imu") || n.Contains("intrastat") || n.Contains("ravvedimento")) return "Fiscale";
        if (n.Contains("pec") || n.Contains("firma digitale") || n.Contains("spid")) return "Identità digitale";
        if (n.Contains("consulenza") || n.Contains("assistenza") || n.Contains("call")) return "Consulenza";
        return "Altri servizi";
    }

    [GeneratedRegex(@"\[[^\]]*]")] private static partial Regex TraQuadre();
    [GeneratedRegex(@"\b(19|20)\d{2}\b")] private static partial Regex Anno();
    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NonAlfanumerici();
    [GeneratedRegex(@"\s+")] private static partial Regex Spazi();
}

/// <summary>Una voce del catalogo che si può aggiungere a una regola per prodotto.</summary>
public sealed record VoceCatalogo(
    string Chiave, int ProdottoId, int? VarianteId, string NomeProdotto, string NomeVariante, string Etichetta,
    string Prezzo, bool FatturazioneAutomatica, IReadOnlyList<VarianteCatalogo> VariantiFatturazione, Servizio Servizio,
    string? Url = null, string? Sku = null);

public sealed record VarianteCatalogo(int VarianteId, string Etichetta, decimal Mesi, string Prezzo, string? Url = null, string? Sku = null);
