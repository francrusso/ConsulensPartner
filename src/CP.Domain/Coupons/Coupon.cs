using System.Text.RegularExpressions;
using CP.Domain.Collaboratori;
using CP.Domain.Common;

namespace CP.Domain.Coupons;

/// <summary>Cliente: il collaboratore porta un cliente diretto. Segnalazione: il cliente arriva da un suo lead (anomalia A7).</summary>
public enum TipoCoupon { Cliente, Segnalazione }

public enum TipoSconto { Percentuale, Fisso }

/// <summary>Uno sconto per tutto il carrello, oppure una percentuale diversa per ogni prodotto (solo WooCommerce).</summary>
public enum ModoSconto { Unico, PerProdotto }

/// <summary>
/// Solo il primo anno (su WooCommerce tutte le rate dei primi 12 mesi; su Stripe solo il primo pagamento, decisione A5),
/// oppure anche dopo, con lo sconto dei rinnovi dal 13° mese (su Stripe non si applica, A5).
/// </summary>
public enum DurataSconto { SoloPrimoAnno, AncheRinnovi }

/// <summary>Chi tra gli associati riceve le retrocessioni: tutti, oppure solo quelli scelti.</summary>
public enum BeneficiariCoupon { Scelti, TuttiGliAssociati }

public enum Piattaforma { WooCommerce, Stripe }

public enum StatoCollegamento { InAttesa, Sincronizzato, Errore }

/// <summary>Un collaboratore associato al coupon e se riceve retrocessioni.</summary>
public sealed record AssociazioneCoupon(Guid CollaboratoreId, bool RiceveCommissione);

/// <summary>Il coupon su una piattaforma: id esterni, stato dell'ultima sincronizzazione e utilizzi registrati là.</summary>
public sealed class CollegamentoPiattaforma
{
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Piattaforma Piattaforma { get; private set; }
    /// <summary>Id del coupon su WooCommerce, o del coupon Stripe.</summary>
    public string? IdEsterno { get; private set; }
    /// <summary>Solo Stripe: id del promotion code (il codice che il cliente inserisce).</summary>
    public string? IdCodicePromozionale { get; private set; }
    public StatoCollegamento Stato { get; private set; }
    /// <summary>Ultima risposta della piattaforma, in JSON (fotografia, non dato da interrogare).</summary>
    public string? Fotografia { get; private set; }
    public int UtilizziEsterni { get; private set; }
    public DateTime? SincronizzatoIl { get; private set; }
    public string? Errore { get; private set; }

    private CollegamentoPiattaforma() { }

    public CollegamentoPiattaforma(Piattaforma piattaforma) { Piattaforma = piattaforma; Stato = StatoCollegamento.InAttesa; }

    public void Sincronizzato(string idEsterno, string? idCodicePromozionale, string? fotografia, int utilizzi, DateTime adesso)
    {
        IdEsterno = idEsterno;
        IdCodicePromozionale = idCodicePromozionale;
        Fotografia = fotografia;
        UtilizziEsterni = Math.Max(0, utilizzi);
        Stato = StatoCollegamento.Sincronizzato;
        SincronizzatoIl = adesso;
        Errore = null;
    }

    public void InErrore(string errore)
    {
        Stato = StatoCollegamento.Errore;
        Errore = errore.Length > 1000 ? errore[..1000] : errore;
    }

    /// <summary>Collegamento importato dal vecchio portale (<c>coupon_platform_links</c>), con il suo Id.</summary>
    public static CollegamentoPiattaforma Importato(Guid id, Piattaforma piattaforma, string? idEsterno, string? idCodicePromozionale,
        StatoCollegamento stato, string? fotografia, int utilizzi, DateTime? sincronizzatoIl, string? errore) => new()
    {
        Id = id, Piattaforma = piattaforma, IdEsterno = idEsterno, IdCodicePromozionale = idCodicePromozionale, Stato = stato,
        Fotografia = fotografia, UtilizziEsterni = Math.Max(0, utilizzi), SincronizzatoIl = sincronizzatoIl,
        Errore = errore is { Length: > 1000 } e ? e[..1000] : errore,
    };
}

/// <summary>
/// Coupon partner: lo usa un cliente al checkout e attribuisce la vendita al proprietario (e agli associati beneficiari).
/// I coupon creati o assegnati nel portale sono "gestiti dal portale": la sincronizzazione da WooCommerce e Stripe non li
/// sovrascrive più, aggiorna solo collegamenti e fotografie. Il codice non cambia dopo la creazione.
/// </summary>
public sealed partial class Coupon : Entity
{
    public const int LunghezzaCodice = 120;
    public const int MassimoProdotti = 500;

    public string Codice { get; private set; } = "";
    public Guid? ProprietarioId { get; private set; }
    public bool Affiliato { get; private set; }
    /// <summary>Tipo per il vecchio plugin WordPress (<c>partner_cliente</c>, <c>affiliate_contatto</c>…), scritto anche nei meta.</summary>
    public string? TipoAffiliato { get; private set; }
    public TipoCoupon Tipo { get; private set; }
    /// <summary>Per i lead del proprietario si usa questo, se ha più coupon di segnalazione attivi (A7).</summary>
    public bool PredefinitoPerLead { get; private set; }
    public TipoSconto TipoSconto { get; private set; }
    public ModoSconto Modo { get; private set; }
    /// <summary>Sconto della prima annualità (con <see cref="ModoSconto.Unico"/>).</summary>
    public decimal Sconto { get; private set; }
    /// <summary>Sconto dal 13° mese (con <see cref="DurataSconto.AncheRinnovi"/> e sconto unico).</summary>
    public decimal ScontoRinnovi { get; private set; }
    public string Valuta { get; private set; } = "EUR";
    /// <summary>Percentuali per prodotto o variante (id WooCommerce → %), prima annualità e rinnovi.</summary>
    public Dictionary<int, decimal> ScontiProdotto { get; private set; } = [];
    public Dictionary<int, decimal> ScontiProdottoRinnovi { get; private set; } = [];
    public List<int> ProdottiInclusi { get; private set; } = [];
    public List<int> ProdottiEsclusi { get; private set; } = [];
    public List<string> ProdottiStripe { get; private set; } = [];
    public DurataSconto Durata { get; private set; }
    public BeneficiariCoupon Beneficiari { get; private set; }
    public int? UtilizziMassimi { get; private set; }
    public DateTime? ValidoFino { get; private set; }
    public bool Attivo { get; private set; } = true;
    public bool GestitoDalPortale { get; private set; }
    /// <summary>Creato o modificato nel portale, oppure con un proprietario: la sincronizzazione non ne cambia i valori.</summary>
    public bool GovernatoDalPortale => GestitoDalPortale || ProprietarioId is not null;
    /// <summary>Utente WordPress proprietario secondo i meta del vecchio plugin (CCM), per collegare il collaboratore.</summary>
    public int? IdProprietarioWordPress { get; private set; }
    public List<AssociazioneCoupon> Associati { get; private set; } = [];
    public List<CollegamentoPiattaforma> Collegamenti { get; private set; } = [];
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Coupon() { }

    /// <summary>Nuovo coupon creato nel portale.</summary>
    public Coupon(DatiCoupon dati, Collaboratore proprietario, DateTime adesso)
    {
        Codice = NormalizzaCodice(dati.Codice);
        CreatoIl = adesso;
        Aggiorna(dati, proprietario, adesso);
    }

    /// <summary>
    /// Dati del coupon dal form dello staff, con le regole del vecchio portale. Il proprietario è sempre tra gli associati;
    /// i beneficiari scelti devono essere associati. Dopo questo il coupon è gestito dal portale.
    /// </summary>
    public void Aggiorna(DatiCoupon d, Collaboratore proprietario, DateTime adesso)
    {
        if (NormalizzaCodice(d.Codice) != Codice) throw new DomainException("Il codice di un coupon esistente non si può cambiare.");
        if (!proprietario.Attivo) throw new DomainException("Riattiva il collaboratore prima di assegnargli un coupon attivo.");
        if (d.Piattaforme.Count == 0) throw new DomainException("Scegli almeno una piattaforma.");
        var valuta = (d.Valuta ?? "EUR").Trim().ToUpperInvariant();
        if (valuta.Length != 3 || !valuta.All(char.IsAsciiLetterUpper)) throw new DomainException("Valuta non valida.");
        if (d.ValidoFino is { } fino && fino < adesso) throw new DomainException("La scadenza del coupon deve essere futura.");
        if (d.UtilizziMassimi is <= 0) throw new DomainException("Il numero massimo di utilizzi deve essere positivo.");

        if (d.Modo == ModoSconto.PerProdotto)
        {
            if (d.TipoSconto != TipoSconto.Percentuale) throw new DomainException("Gli sconti differenziati per prodotto devono essere percentuali.");
            if (d.Piattaforme.Contains(Piattaforma.Stripe))
                throw new DomainException("Stripe consente un solo valore per codice promozionale: per gli sconti diversi per prodotto scegli solo WooCommerce.");
            ControllaScontiProdotto(d.ScontiProdotto, "Controlla i prodotti scelti");
            if (d.Durata == DurataSconto.AncheRinnovi) ControllaScontiProdotto(d.ScontiProdottoRinnovi ?? d.ScontiProdotto, "Controlla gli sconti sui rinnovi per prodotto");
        }
        else
        {
            if (d.Sconto <= 0) throw new DomainException("Inserisci uno sconto valido.");
            if (d.TipoSconto == TipoSconto.Percentuale && d.Sconto > 100) throw new DomainException("Lo sconto percentuale non può superare il 100%.");
            if (d.Durata == DurataSconto.AncheRinnovi)
            {
                if (d.ScontoRinnovi is not > 0) throw new DomainException("Inserisci uno sconto valido per i rinnovi.");
                if (d.TipoSconto == TipoSconto.Percentuale && d.ScontoRinnovi > 100) throw new DomainException("Lo sconto percentuale sui rinnovi non può superare il 100%.");
            }
        }
        var inclusi = d.Modo == ModoSconto.PerProdotto ? d.ScontiProdotto.Keys.Order().ToList() : d.ProdottiInclusi.Distinct().ToList();
        var esclusi = d.Modo == ModoSconto.PerProdotto ? [] : d.ProdottiEsclusi.Distinct().ToList();
        if (inclusi.Concat(esclusi).Any(id => id <= 0)) throw new DomainException("Gli id dei prodotti devono essere numeri positivi.");
        if (inclusi.Intersect(esclusi).Any()) throw new DomainException("Un prodotto non può essere insieme incluso ed escluso.");

        var associati = d.Associati.Append(proprietario.Id).Distinct().ToList();
        var beneficiari = d.Beneficiari == BeneficiariCoupon.TuttiGliAssociati ? associati : d.BeneficiariScelti.Distinct().ToList();
        if (beneficiari.Count == 0 || beneficiari.Any(b => !associati.Contains(b)))
            throw new DomainException("Scegli almeno un beneficiario tra i collaboratori associati.");

        ProprietarioId = proprietario.Id;
        Affiliato = true;
        Attivo = true;
        GestitoDalPortale = true;
        // Come resolveCouponType del vecchio portale: i codici SEGNALAZIONE… e SEGNALAZIONI… sono sempre di segnalazione.
        Tipo = TipoDaCodice(Codice, d.Tipo == TipoCoupon.Segnalazione ? "lead" : null);
        PredefinitoPerLead = Tipo == TipoCoupon.Segnalazione && d.PredefinitoPerLead;
        TipoAffiliato = $"{PrefissoTipo(proprietario.Tipo)}_{(Tipo == TipoCoupon.Segnalazione ? "contatto" : "cliente")}";
        IdProprietarioWordPress = proprietario.IdUtenteWordPress;
        TipoSconto = d.TipoSconto;
        Modo = d.Modo;
        Sconto = d.Modo == ModoSconto.PerProdotto ? 0 : Math.Round(d.Sconto, 2);
        ScontoRinnovi = d.Modo == ModoSconto.PerProdotto ? 0 : Math.Round(d.Durata == DurataSconto.AncheRinnovi ? d.ScontoRinnovi!.Value : d.Sconto, 2);
        ScontiProdotto = d.Modo == ModoSconto.PerProdotto ? Arrotonda(d.ScontiProdotto) : [];
        ScontiProdottoRinnovi = d.Modo == ModoSconto.PerProdotto ? Arrotonda(d.ScontiProdottoRinnovi ?? d.ScontiProdotto) : [];
        Valuta = valuta;
        ProdottiInclusi = inclusi;
        ProdottiEsclusi = esclusi;
        ProdottiStripe = d.ProdottiStripe.Select(p => p.Trim()).Where(p => p.Length > 0).Distinct().ToList();
        Durata = d.Durata;
        Beneficiari = d.Beneficiari;
        UtilizziMassimi = d.UtilizziMassimi;
        ValidoFino = d.ValidoFino;
        Associati = associati.Select(id => new AssociazioneCoupon(id, beneficiari.Contains(id))).ToList();
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Chi riceve le retrocessioni di una vendita con questo coupon: il proprietario (diretta) e gli altri beneficiari (rete).
    /// Senza associati, solo il proprietario. Come <c>coupon-beneficiaries.ts</c> del vecchio portale.
    /// </summary>
    public (bool Diretto, IReadOnlyList<Guid> Rete) BeneficiariDi(Guid principale)
    {
        var scelti = Associati.Count == 0
            ? [principale]
            : Associati.Where(a => Beneficiari == BeneficiariCoupon.TuttiGliAssociati || a.RiceveCommissione).Select(a => a.CollaboratoreId).ToHashSet();
        return (scelti.Contains(principale), scelti.Where(id => id != principale).ToList());
    }

    /// <summary>La policy che il connettore WooCommerce legge dai meta del coupon (schema versione 1).</summary>
    public PoliticaCoupon Politica() => new(
        1, Id.ToString(), TipoSconto == TipoSconto.Percentuale ? "percent" : "fixed", Modo == ModoSconto.PerProdotto ? "product" : "global",
        new FaseSconto(Sconto, ScontiProdotto.ToDictionary(p => p.Key.ToString(), p => p.Value)),
        new FaseRinnovo(Durata == DurataSconto.AncheRinnovi, 12, ScontoRinnovi, ScontiProdottoRinnovi.ToDictionary(p => p.Key.ToString(), p => p.Value)),
        ProdottiInclusi, ProdottiEsclusi);

    public void Disattiva(DateTime adesso) { Attivo = false; AggiornatoIl = adesso; }

    /// <summary>Per i lead del proprietario non è più il predefinito (un altro lo è diventato).</summary>
    public void TogliPredefinitoPerLead(DateTime adesso) { PredefinitoPerLead = false; AggiornatoIl = adesso; }

    /// <summary>Il collaboratore diventa proprietario di un coupon importato (sincronizzazione dei collaboratori).</summary>
    public void AssegnaProprietarioImportato(Guid collaboratoreId, DateTime adesso)
    {
        ProprietarioId = collaboratoreId;
        if (!Associati.Any(a => a.CollaboratoreId == collaboratoreId)) Associati.Add(new AssociazioneCoupon(collaboratoreId, true));
        AggiornatoIl = adesso;
    }

    public CollegamentoPiattaforma Collegamento(Piattaforma p)
    {
        var c = Collegamenti.FirstOrDefault(x => x.Piattaforma == p);
        if (c is null) Collegamenti.Add(c = new CollegamentoPiattaforma(p));
        return c;
    }

    public void TogliCollegamento(Piattaforma p) => Collegamenti.RemoveAll(c => c.Piattaforma == p);

    /// <summary>Utilizzi del coupon registrati da WooCommerce e Stripe (dalle ultime fotografie).</summary>
    public int UtilizziEsterni => Collegamenti.Sum(c => c.UtilizziEsterni);

    /// <summary>
    /// Coupon letto da WooCommerce o Stripe. Un coupon gestito dal portale non si sovrascrive; gli altri prendono i valori della
    /// piattaforma. Il tipo segnalazione si riconosce dal codice (SEGNALAZIONE…/SEGNALAZIONI…, A7) o dal tipo dichiarato.
    /// </summary>
    public static Coupon DaImportazione(DatiImportati d, DateTime adesso)
    {
        var c = new Coupon { Codice = NormalizzaCodice(d.Codice), CreatoIl = adesso };
        c.AggiornaDaImportazione(d, adesso);
        return c;
    }

    /// <summary>
    /// Coupon importato dal vecchio portale con il suo Id, proprietario, associati e collegamenti. I valori si prendono come
    /// sono (il vecchio portale li aveva già validati); il codice si normalizza come quello dei coupon nuovi.
    /// </summary>
    public static Coupon Importato(Guid id, string codice, Guid? proprietarioId, bool affiliato, string? tipoAffiliato, TipoCoupon tipo,
        TipoSconto tipoSconto, ModoSconto modo, decimal sconto, decimal scontoRinnovi, string? valuta, Dictionary<int, decimal> scontiProdotto,
        Dictionary<int, decimal> scontiProdottoRinnovi, List<int> prodottiInclusi, List<int> prodottiEsclusi, List<string> prodottiStripe,
        DurataSconto durata, BeneficiariCoupon beneficiari, int? utilizziMassimi, DateTime? validoFino, bool attivo, bool gestitoDalPortale,
        int? idProprietarioWordPress, IEnumerable<AssociazioneCoupon> associati, IEnumerable<CollegamentoPiattaforma> collegamenti,
        DateTime creatoIl, DateTime aggiornatoIl) => new()
    {
        Id = id, Codice = NormalizzaCodice(codice), ProprietarioId = proprietarioId, Affiliato = affiliato || proprietarioId is not null,
        TipoAffiliato = tipoAffiliato, Tipo = tipo, TipoSconto = tipoSconto, Modo = modo, Sconto = sconto, ScontoRinnovi = scontoRinnovi,
        Valuta = (valuta ?? "EUR").ToUpperInvariant(), ScontiProdotto = scontiProdotto, ScontiProdottoRinnovi = scontiProdottoRinnovi,
        ProdottiInclusi = prodottiInclusi, ProdottiEsclusi = prodottiEsclusi, ProdottiStripe = prodottiStripe, Durata = durata,
        Beneficiari = beneficiari, UtilizziMassimi = utilizziMassimi, ValidoFino = validoFino, Attivo = attivo, GestitoDalPortale = gestitoDalPortale,
        IdProprietarioWordPress = idProprietarioWordPress, Associati = associati.ToList(), Collegamenti = collegamenti.ToList(),
        CreatoIl = creatoIl, AggiornatoIl = aggiornatoIl,
    };

    /// <summary>
    /// Valori letti dalla piattaforma. Non tocca i coupon gestiti dal portale né quelli che hanno già un proprietario (come
    /// <c>portal-ownership.ts</c>: un coupon assegnato lo governa il portale anche prima della sua prossima esportazione).
    /// </summary>
    public void AggiornaDaImportazione(DatiImportati d, DateTime adesso)
    {
        if (GovernatoDalPortale) return;
        Affiliato = d.Affiliato || ProprietarioId is not null;
        TipoAffiliato = d.TipoAffiliato ?? TipoAffiliato;
        IdProprietarioWordPress = d.IdProprietarioWordPress ?? IdProprietarioWordPress;
        Tipo = TipoDaCodice(Codice, d.TipoDichiarato);
        TipoSconto = d.TipoSconto;
        Modo = d.ScontiProdotto.Count > 0 ? ModoSconto.PerProdotto : ModoSconto.Unico;
        Sconto = Modo == ModoSconto.PerProdotto ? 0 : d.Sconto;
        ScontoRinnovi = d.ScontoRinnovi ?? Sconto;
        ScontiProdotto = d.ScontiProdotto;
        ScontiProdottoRinnovi = d.ScontiProdottoRinnovi;
        Valuta = (d.Valuta ?? "EUR").ToUpperInvariant();
        ProdottiInclusi = d.ProdottiInclusi;
        ProdottiEsclusi = d.ProdottiEsclusi;
        Durata = d.Durata;
        UtilizziMassimi = d.UtilizziMassimi;
        ValidoFino = d.ValidoFino;
        Attivo = d.Attivo;
        AggiornatoIl = adesso;
    }

    /// <summary>Regola unica per il tipo dei coupon importati: SEGNALAZIONE… e SEGNALAZIONI… sono sempre di segnalazione.</summary>
    public static TipoCoupon TipoDaCodice(string codice, string? tipoDichiarato)
    {
        var c = codice.Trim().ToUpperInvariant();
        if (c.StartsWith("SEGNALAZIONE", StringComparison.Ordinal) || c.StartsWith("SEGNALAZIONI", StringComparison.Ordinal)) return TipoCoupon.Segnalazione;
        return tipoDichiarato is "lead" ? TipoCoupon.Segnalazione : TipoCoupon.Cliente;
    }

    public static string NormalizzaCodice(string? codice)
    {
        var c = Guard.NotEmpty(codice, "Codice").ToUpperInvariant();
        if (c.Length > LunghezzaCodice || !CodiceValido().IsMatch(c))
            throw new DomainException("Il codice può contenere solo lettere, numeri, punto, trattino e underscore.");
        return c;
    }

    /// <summary>Prefisso del tipo per il plugin WordPress, nei valori del vecchio portale.</summary>
    public static string PrefissoTipo(TipoCollaboratore t) => t switch
    {
        TipoCollaboratore.Affiliato => "affiliate",
        TipoCollaboratore.Influencer => "influencer",
        _ => "partner",
    };

    private static void ControllaScontiProdotto(IReadOnlyDictionary<int, decimal> sconti, string messaggio)
    {
        if (sconti.Count == 0 || sconti.Count > MassimoProdotti || sconti.Any(s => s.Key <= 0 || s.Value <= 0 || s.Value > 100))
            throw new DomainException($"{messaggio}: ogni prodotto una sola volta, con uno sconto tra 0,01% e 100%.");
    }

    private static Dictionary<int, decimal> Arrotonda(IReadOnlyDictionary<int, decimal> sconti) =>
        sconti.ToDictionary(s => s.Key, s => Math.Round(s.Value, 2));

    [GeneratedRegex("^[A-Z0-9][A-Z0-9._-]*$")]
    private static partial Regex CodiceValido();
}

/// <summary>Dati di un coupon dal form dello staff.</summary>
public sealed record DatiCoupon(
    string Codice, TipoCoupon Tipo, bool PredefinitoPerLead, TipoSconto TipoSconto, ModoSconto Modo, decimal Sconto, decimal? ScontoRinnovi,
    IReadOnlyDictionary<int, decimal> ScontiProdotto, IReadOnlyDictionary<int, decimal>? ScontiProdottoRinnovi,
    IReadOnlyList<int> ProdottiInclusi, IReadOnlyList<int> ProdottiEsclusi, IReadOnlyList<string> ProdottiStripe,
    DurataSconto Durata, BeneficiariCoupon Beneficiari, IReadOnlyList<Guid> Associati, IReadOnlyList<Guid> BeneficiariScelti,
    int? UtilizziMassimi, DateTime? ValidoFino, IReadOnlyList<Piattaforma> Piattaforme, string? Valuta = "EUR");

/// <summary>Dati di un coupon letti da WooCommerce o Stripe.</summary>
public sealed record DatiImportati(
    string Codice, bool Affiliato, string? TipoAffiliato, int? IdProprietarioWordPress, string? TipoDichiarato,
    TipoSconto TipoSconto, decimal Sconto, decimal? ScontoRinnovi, Dictionary<int, decimal> ScontiProdotto, Dictionary<int, decimal> ScontiProdottoRinnovi,
    List<int> ProdottiInclusi, List<int> ProdottiEsclusi, DurataSconto Durata, int? UtilizziMassimi, DateTime? ValidoFino, bool Attivo, string? Valuta);

/// <summary>Policy del coupon per il connettore WooCommerce (meta <c>_consulens_coupon_policy</c>, schema v1).</summary>
public sealed record PoliticaCoupon(int Version, string CouponId, string DiscountType, string Mode, FaseSconto Initial, FaseRinnovo Renewal,
    IReadOnlyList<int> ProductIds, IReadOnlyList<int> ExcludedProductIds);

public sealed record FaseSconto(decimal Amount, IReadOnlyDictionary<string, decimal> Products);

public sealed record FaseRinnovo(bool Enabled, int StartsAfterMonths, decimal Amount, IReadOnlyDictionary<string, decimal> Products);

public static class NomiCoupon
{
    public static string Nome(this TipoCoupon t) => t == TipoCoupon.Segnalazione ? "Segnalazione" : "Cliente diretto";
    public static string Nome(this Piattaforma p) => p == Piattaforma.WooCommerce ? "WooCommerce" : "Stripe";
    public static string Nome(this DurataSconto d) => d == DurataSconto.AncheRinnovi ? "Anche dal secondo anno" : "Solo il primo anno";
}
