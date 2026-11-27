using CP.Domain.Common;

namespace CP.Domain.RegoleEconomiche;

public enum TipoCalcolo
{
    /// <summary>Importo fisso per vendita, quantità ignorata.</summary>
    Fisso,
    /// <summary>Percentuale sul totale di riga, senza IVA e spedizione (anomalia A3).</summary>
    Percentuale,
    /// <summary>Importi per prodotto o variante WooCommerce, riga per riga; è l'unico tipo con retrocessioni di rete.</summary>
    PerProdotto,
}

public enum ModoValore { Fisso, Percentuale }

/// <summary>
/// Manuale: la riga vale per un prodotto o una variante precisa. Automatica: vale per le varianti di fatturazione
/// (mensile, trimestrale, annuale…) di un prodotto, con l'importo riportato ai mesi di ogni variante (× mesi / 12).
/// </summary>
public enum Fatturazione { Manuale, Automatica }

/// <summary>Una variante di fatturazione di una riga automatica.</summary>
public sealed record VarianteFatturazione(int VarianteId, string Etichetta, decimal Mesi);

/// <summary>Importi di una riga: prima vendita e rinnovo, cliente diretto o segnalato (lead), diretti e di rete.</summary>
public sealed record ImportiRiga(
    decimal Diretto, decimal Lead,
    decimal RinnovoDiretto, decimal RinnovoLead,
    decimal ReteDiretto, decimal ReteLead,
    decimal RinnovoReteDiretto, decimal RinnovoReteLead)
{
    public IEnumerable<decimal> Tutti => [Diretto, Lead, RinnovoDiretto, RinnovoLead, ReteDiretto, ReteLead, RinnovoReteDiretto, RinnovoReteLead];

    /// <summary>Senza rinnovi gli importi dei rinnovi ricopiano quelli della prima vendita, come nel vecchio portale.</summary>
    public ImportiRiga SenzaRinnovi() => this with
    {
        RinnovoDiretto = Diretto, RinnovoLead = Lead, RinnovoReteDiretto = ReteDiretto, RinnovoReteLead = ReteLead,
    };
}

/// <summary>Riga di una regola per prodotto: a quale prodotto o variante si applica e con quali importi.</summary>
public sealed class RigaProdotto
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public int ProdottoId { get; private set; }
    public int? VarianteId { get; private set; }
    public string NomeProdotto { get; private set; } = "";
    public string NomeVariante { get; private set; } = "";
    public ModoValore Modo { get; private set; }
    public Fatturazione Fatturazione { get; private set; }
    public List<VarianteFatturazione> VariantiFatturazione { get; private set; } = [];
    public ImportiRiga Importi { get; private set; } = null!;
    /// <summary>Servizio del catalogo (es. "Tenuta contabile forfettaria"), per raggruppare le righe e per l'analisi dei contratti.</summary>
    public string ServizioChiave { get; private set; } = "";
    public string ServizioNome { get; private set; } = "";
    public string ServizioCategoria { get; private set; } = "";

    private RigaProdotto() { }

    public RigaProdotto(int prodottoId, int? varianteId, string nomeProdotto, string? nomeVariante, ModoValore modo,
        Fatturazione fatturazione, IEnumerable<VarianteFatturazione> variantiFatturazione, ImportiRiga importi,
        string? servizioChiave = null, string? servizioNome = null, string? servizioCategoria = null)
    {
        if (prodottoId <= 0) throw new DomainException("Ogni riga deve indicare un prodotto WooCommerce valido.");
        if (varianteId is <= 0) throw new DomainException("La variante WooCommerce indicata non è valida.");
        NomeProdotto = Guard.Testo(nomeProdotto, "Prodotto", 300);
        NomeVariante = (nomeVariante ?? "").Trim();
        ProdottoId = prodottoId;
        Modo = modo;
        Fatturazione = fatturazione;
        VariantiFatturazione = fatturazione == Fatturazione.Automatica ? variantiFatturazione.ToList() : [];
        // La riga automatica vale per le sue varianti di fatturazione, non per una variante singola.
        VarianteId = fatturazione == Fatturazione.Automatica ? null : varianteId;
        if (fatturazione == Fatturazione.Automatica && (VariantiFatturazione.Count == 0
            || VariantiFatturazione.Any(v => v.VarianteId <= 0 || string.IsNullOrWhiteSpace(v.Etichetta) || v.Mesi <= 0)))
            throw new DomainException($"{Etichetta}: la fatturazione automatica vuole le varianti con etichetta e mesi.");
        if (importi.Tutti.Any(v => v < 0)) throw new DomainException($"{Etichetta}: gli importi non possono essere negativi.");
        if (modo == ModoValore.Percentuale && importi.Tutti.Any(v => v > 100))
            throw new DomainException($"{Etichetta}: una percentuale non può superare il 100%.");
        Importi = importi with
        {
            Diretto = Math.Round(importi.Diretto, 2), Lead = Math.Round(importi.Lead, 2),
            RinnovoDiretto = Math.Round(importi.RinnovoDiretto, 2), RinnovoLead = Math.Round(importi.RinnovoLead, 2),
            ReteDiretto = Math.Round(importi.ReteDiretto, 2), ReteLead = Math.Round(importi.ReteLead, 2),
            RinnovoReteDiretto = Math.Round(importi.RinnovoReteDiretto, 2), RinnovoReteLead = Math.Round(importi.RinnovoReteLead, 2),
        };
        ServizioChiave = Taglia(servizioChiave, 140);
        ServizioNome = Taglia(servizioNome, 180);
        ServizioCategoria = Taglia(servizioCategoria, 120);
    }

    public string Etichetta => NomeVariante.Length > 0 ? $"{NomeProdotto} · {NomeVariante}" : NomeProdotto;

    /// <summary>
    /// A cosa si applica la riga: <c>variation:id</c> o <c>product:id</c>; una riga automatica vale per ognuna delle sue
    /// varianti. Due righe della stessa regola non possono avere un bersaglio in comune.
    /// </summary>
    public IEnumerable<string> Bersagli => Fatturazione == Fatturazione.Automatica
        ? VariantiFatturazione.Select(v => $"variation:{v.VarianteId}")
        : [VarianteId is { } v ? $"variation:{v}" : $"product:{ProdottoId}"];

    internal RigaProdotto PerRinnovi(bool valeAncheRinnovi) =>
        valeAncheRinnovi ? this : new RigaProdotto
        {
            Id = Id, ProdottoId = ProdottoId, VarianteId = VarianteId, NomeProdotto = NomeProdotto, NomeVariante = NomeVariante, Modo = Modo,
            Fatturazione = Fatturazione, VariantiFatturazione = VariantiFatturazione, Importi = Importi.SenzaRinnovi(),
            ServizioChiave = ServizioChiave, ServizioNome = ServizioNome, ServizioCategoria = ServizioCategoria,
        };

    private static string Taglia(string? testo, int massimo)
    {
        var t = (testo ?? "").Trim();
        return t.Length > massimo ? t[..massimo] : t;
    }
}

/// <summary>
/// Regola economica di un contratto: quanto spetta al collaboratore per una vendita. Fissa, percentuale o per prodotto.
/// Una sola regola può essere predefinita, e una predefinita è sempre attiva. Disattivarla non cancella lo storico.
/// </summary>
public sealed class RegolaEconomica : Entity
{
    public const int LunghezzaNome = 180;

    public string Nome { get; private set; } = "";
    public TipoCalcolo Tipo { get; private set; }
    /// <summary>Importo per vendita, solo per le regole fisse.</summary>
    public decimal? Importo { get; private set; }
    /// <summary>Percentuale (4 decimali), solo per le regole a percentuale.</summary>
    public decimal? Percentuale { get; private set; }
    public string Valuta { get; private set; } = "EUR";
    public bool ValeAncheRinnovi { get; private set; }
    /// <summary>Valore sui rinnovi per le regole fisse e a percentuale (per prodotto è nelle righe).</summary>
    public decimal? ValoreRinnovo { get; private set; }
    public bool Predefinita { get; private set; }
    public bool Attiva { get; private set; } = true;
    public List<RigaProdotto> Righe { get; private set; } = [];
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private RegolaEconomica() { }

    public RegolaEconomica(DatiRegola dati, DateTime adesso)
    {
        CreatoIl = adesso;
        Aggiorna(dati, adesso);
    }

    public void Aggiorna(DatiRegola d, DateTime adesso)
    {
        Nome = Guard.Testo(d.Nome, "Nome", LunghezzaNome);
        var valuta = (d.Valuta ?? "EUR").Trim().ToUpperInvariant();
        if (valuta.Length != 3 || !valuta.All(char.IsAsciiLetterUpper))
            throw new DomainException("La valuta deve essere un codice ISO di tre lettere.");
        Valuta = valuta;
        Tipo = d.Tipo;
        ValeAncheRinnovi = d.ValeAncheRinnovi;

        Importo = null;
        Percentuale = null;
        ValoreRinnovo = null;
        Righe = [];
        switch (d.Tipo)
        {
            case TipoCalcolo.Fisso:
                Importo = Math.Round(NonNegativo(d.Valore, "valore"), 2);
                if (d.ValeAncheRinnovi) ValoreRinnovo = Math.Round(NonNegativo(d.ValoreRinnovo, "valore sui rinnovi"), 2);
                break;
            case TipoCalcolo.Percentuale:
                Percentuale = Math.Round(Massimo100(NonNegativo(d.Valore, "valore")), 4);
                if (d.ValeAncheRinnovi) ValoreRinnovo = Math.Round(Massimo100(NonNegativo(d.ValoreRinnovo, "valore sui rinnovi")), 4);
                break;
            case TipoCalcolo.PerProdotto:
                var righe = d.Righe.Select(r => r.PerRinnovi(d.ValeAncheRinnovi)).ToList();
                if (righe.Count == 0)
                    throw new DomainException("Aggiungi almeno un prodotto o una variante WooCommerce con gli importi.");
                var bersagli = righe.SelectMany(r => r.Bersagli).ToList();
                if (bersagli.Count != bersagli.Distinct().Count())
                    throw new DomainException("Lo stesso prodotto o la stessa variante compare in più righe.");
                Righe = righe;
                break;
        }

        Predefinita = d.Predefinita;
        // Una regola predefinita è sempre attiva.
        Attiva = d.Predefinita || d.Attiva;
        AggiornatoIl = adesso;
    }

    public void Disattiva(DateTime adesso) { Attiva = false; Predefinita = false; AggiornatoIl = adesso; }

    /// <summary>Un'altra regola è diventata predefinita: questa smette di esserlo.</summary>
    public void TogliPredefinita(DateTime adesso) { Predefinita = false; AggiornatoIl = adesso; }

    /// <summary>Lo stesso nome a meno di maiuscole, come nel vecchio portale (gli accenti contano).</summary>
    public static bool StessoNome(string a, string b) =>
        string.Compare(a.Trim(), b.Trim(), System.Globalization.CultureInfo.GetCultureInfo("it-IT"),
            System.Globalization.CompareOptions.IgnoreCase) == 0;

    private static decimal NonNegativo(decimal? valore, string campo) =>
        valore is { } v && v >= 0 ? v : throw new DomainException($"Inserisci un {campo} valido.");

    private static decimal Massimo100(decimal v) =>
        v <= 100 ? v : throw new DomainException("La percentuale non può superare il 100%.");

    /// <summary>Regola importata dal vecchio portale, con il suo Id originale.</summary>
    public static RegolaEconomica Importata(Guid id, DatiRegola dati, DateTime creatoIl, DateTime aggiornatoIl) =>
        new(dati, creatoIl) { Id = id, AggiornatoIl = aggiornatoIl };
}

/// <summary>Dati di una regola economica. <see cref="Valore"/> è l'importo o la percentuale (non serve per le regole per prodotto).</summary>
public sealed record DatiRegola(
    string Nome, TipoCalcolo Tipo, decimal? Valore, bool ValeAncheRinnovi, decimal? ValoreRinnovo,
    IReadOnlyList<RigaProdotto> Righe, bool Predefinita, bool Attiva, string? Valuta = "EUR");

public static class NomiRegole
{
    public static string Nome(this TipoCalcolo t) => t switch
    {
        TipoCalcolo.Fisso => "Importo fisso",
        TipoCalcolo.Percentuale => "Percentuale",
        TipoCalcolo.PerProdotto => "Per prodotto",
        _ => t.ToString(),
    };
}
