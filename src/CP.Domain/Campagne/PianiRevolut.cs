using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CP.Domain.Common;

namespace CP.Domain.Campagne;

/// <summary>I cinque piani Revolut: ogni codice nuovo appartiene a uno solo.</summary>
public enum PianoRevolut { Standard, Plus, Premium, Metal, Ultra }

/// <summary>
/// Fascia del protocollo del plugin 0.6.16 (<c>tier</c>): Standard/Plus = base, Premium/Metal/Ultra = premium. La decide il
/// piano; i lotti precedenti hanno solo la fascia. Dall'accordo attuale con Revolut ogni codice dà solo la prova gratuita e
/// l'apertura P.IVA è sempre gratuita, senza crediti (decisione 7 del piano): la fascia non cambia nulla per il cliente,
/// resta solo perché il plugin la richiede e non si mostra né si modifica.
/// </summary>
public enum FasciaBeneficio { Base, Premium }

public static partial class PianiRevolut
{
    public static readonly IReadOnlyList<PianoRevolut> Tutti = Enum.GetValues<PianoRevolut>();

    /// <summary>Lettera del prefisso: <c>REV-S…</c>, <c>REV-L…</c>, <c>REV-P…</c>, <c>REV-M…</c>, <c>REV-U…</c>.</summary>
    public static char Prefisso(this PianoRevolut p) => p switch
    {
        PianoRevolut.Standard => 'S',
        PianoRevolut.Plus => 'L',
        PianoRevolut.Premium => 'P',
        PianoRevolut.Metal => 'M',
        _ => 'U',
    };

    public static FasciaBeneficio Fascia(this PianoRevolut p) =>
        p is PianoRevolut.Standard or PianoRevolut.Plus ? FasciaBeneficio.Base : FasciaBeneficio.Premium;

    public static string Nome(this PianoRevolut p) => p.ToString();

    /// <summary>Valori del vecchio portale e del plugin (<c>standard</c>, <c>base</c>…).</summary>
    public static string Codice(this PianoRevolut p) => p.ToString().ToLowerInvariant();
    public static string Codice(this FasciaBeneficio f) => f == FasciaBeneficio.Base ? "base" : "premium";
    public static PianoRevolut? PianoDa(string? valore) => Tutti.Cast<PianoRevolut?>().FirstOrDefault(p => p!.Value.Codice() == valore);
    public static FasciaBeneficio? FasciaDa(string? valore) => valore switch { "base" => FasciaBeneficio.Base, "premium" => FasciaBeneficio.Premium, _ => null };
}

/// <summary>Un codice appena generato: il testo (da consegnare), la sua impronta e l'etichetta mascherata.</summary>
public sealed record CodiceGenerato(string Codice, string Impronta, string Etichetta);

/// <summary>
/// Codici delle campagne (<c>lib/partner-campaigns.ts</c>): <c>REV-</c>, la lettera del piano e caratteri casuali da un
/// alfabeto senza simboli ambigui (niente I, O, 0, 1). WooCommerce riceve solo l'impronta SHA-256 del codice maiuscolo.
/// </summary>
public static partial class CodiciCampagna
{
    public const string Alfabeto = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public const int MassimoLotto = 500;

    /// <summary>
    /// Genera codici diversi tra loro e la cui impronta non è in <paramref name="occupata"/>. <paramref name="lunghezza"/>:
    /// 6 finché il plugin 0.6.16 accetta solo quelli; come coupon nativi di WooCommerce (fase 10, senza limite ai tentativi) 10.
    /// </summary>
    public static List<CodiceGenerato> Genera(PianoRevolut piano, int quantita, Func<string, bool> occupata, int lunghezza)
    {
        if (quantita is < 1 or > MassimoLotto) throw new DomainException($"Scegli una quantità tra 1 e {MassimoLotto}.");
        if (lunghezza is < 6 or > 12) throw new DomainException("Lunghezza dei codici non valida.");
        var codici = new Dictionary<string, CodiceGenerato>();
        Span<byte> casuali = stackalloc byte[lunghezza];
        while (codici.Count < quantita)
        {
            RandomNumberGenerator.Fill(casuali);
            var sb = new StringBuilder("REV-").Append(piano.Prefisso());
            foreach (var b in casuali) sb.Append(Alfabeto[b & 31]);
            var codice = sb.ToString();
            var impronta = Impronta(codice);
            if (!codici.ContainsKey(impronta) && !occupata(impronta)) codici[impronta] = new CodiceGenerato(codice, impronta, Etichetta(codice));
        }
        return codici.Values.ToList();
    }

    /// <summary>SHA-256 esadecimale del codice maiuscolo e senza spazi (come <c>cpc_digest</c> del plugin).</summary>
    public static string Impronta(string codice) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(codice.Trim().ToUpperInvariant())));

    /// <summary>Codice mascherato per gli elenchi: <c>REV-S…QX4</c>.</summary>
    public static string Etichetta(string codice) => $"{codice[..5]}…{codice[^3..]}";

    /// <summary>Formati accettati: nuovi (da 6 a 12 caratteri dopo il piano), e quelli dei lotti di prova precedenti.</summary>
    public static bool Valido(string codice) => FormatoCodice().IsMatch(codice.Trim());

    /// <summary>
    /// Recupero dei codici di un lotto da un CSV scaricato in precedenza (<c>matchPartnerCodeImport</c>): ogni codice deve
    /// appartenere al lotto, altrimenti nulla cambia. Le righe possono avere una o più colonne; l'intestazione si ignora.
    /// </summary>
    public static List<(Guid Id, string Codice)> Abbina(string csv, IReadOnlyCollection<(Guid Id, string Impronta)> delLotto)
    {
        var trovati = new List<string>();
        foreach (var riga in csv.TrimStart('﻿').Split('\n'))
            foreach (var cella in riga.Split(',', ';'))
            {
                var valore = cella.Trim().Trim('"').Trim();
                if (valore.Length == 0 || valore.Equals("codice", StringComparison.OrdinalIgnoreCase) || valore.StartsWith("Revolut", StringComparison.OrdinalIgnoreCase)
                    || PianiRevolut.Tutti.Any(p => p.Nome().Equals(valore, StringComparison.OrdinalIgnoreCase))) continue;
                if (!Valido(valore)) throw new DomainException("Il CSV contiene un codice non valido.");
                trovati.Add(valore.ToUpperInvariant());
            }
        var codici = trovati.Distinct().ToList();
        if (codici.Count is 0 or > MassimoLotto) throw new DomainException($"Il CSV deve contenere da 1 a {MassimoLotto} codici.");
        var perImpronta = delLotto.ToDictionary(c => c.Impronta, c => c.Id);
        return codici.Select(c => perImpronta.TryGetValue(Impronta(c), out var id)
            ? (id, c) : throw new DomainException("Uno o più codici non appartengono al lotto selezionato. Nessun codice è stato modificato.")).ToList();
    }

    [GeneratedRegex("^(?:REV-[BSLPMU][A-HJ-NP-Z2-9]{6,12}|[A-HJ-NP-Z2-9]{10}|REV-[BP]-[A-F0-9]{32})$", RegexOptions.IgnoreCase)]
    private static partial Regex FormatoCodice();
}
