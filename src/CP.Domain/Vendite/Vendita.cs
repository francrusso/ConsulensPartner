using System.Globalization;
using CP.Domain.Common;
using CP.Domain.Coupons;

namespace CP.Domain.Vendite;

/// <summary>Cliente diretto del collaboratore o arrivato da un suo lead: decide quali importi della regola si usano.</summary>
public enum OrigineCliente { Diretto, Lead }

/// <summary>Riga dell'ordine WooCommerce: <see cref="Totale"/> è dopo lo sconto, senza IVA, spedizione e commissioni.</summary>
public sealed record RigaVendita(int ProdottoId, int VarianteId, string Nome, int Quantita, decimal Totale);

/// <summary>
/// Decorrenza di una rata d'abbonamento, come la scrive il connettore WooCommerce (<c>consulens_commission_periods</c>):
/// quando è iniziato l'abbonamento e a quale periodo si riferisce la rata. Le date restano testo, com'erano nell'ordine.
/// </summary>
public sealed record PeriodoCommissione(int ProdottoId, int VarianteId, int Mesi, string InizioIl, string PeriodoIl);

/// <summary>
/// Collaboratori scelti a mano per un abbonamento (senza coupon o con un coupon non univoco): il principale riceve la
/// commissione diretta, gli altri quella di rete, senza seguire la gerarchia.
/// </summary>
public sealed record AttribuzioneManuale(Guid PrincipaleId, IReadOnlyList<Guid> Rete, OrigineCliente Origine)
{
    public const int MassimoRete = 30;

    /// <summary>Come <c>parseManualAttribution</c>: rete senza doppioni né il principale, in ordine.</summary>
    public static AttribuzioneManuale Crea(Guid principaleId, IEnumerable<Guid> rete, OrigineCliente origine)
    {
        if (principaleId == Guid.Empty) throw new DomainException("Seleziona il collaboratore principale.");
        var altri = rete.Where(id => id != Guid.Empty && id != principaleId).Distinct().Order().ToList();
        if (altri.Count > MassimoRete) throw new DomainException($"Al massimo {MassimoRete} collaboratori di rete.");
        return new AttribuzioneManuale(principaleId, altri, origine);
    }

    public bool Uguale(AttribuzioneManuale? altra) =>
        altra is not null && altra.PrincipaleId == PrincipaleId && altra.Origine == Origine && altra.Rete.SequenceEqual(Rete);
}

/// <summary>Abbonamento da cui viene un ordine di rinnovo, con il coupon ereditato o l'attribuzione manuale.</summary>
public sealed record AttribuzioneAbbonamento(long AbbonamentoId, long PrimoOrdineId, string? CodiceCoupon, AttribuzioneManuale? Manuale);

/// <summary>Dati di una vendita letti da WooCommerce o Stripe.</summary>
public sealed record DatiVendita(
    Piattaforma Piattaforma, string IdEsterno, Guid? CollaboratoreId, Guid? CouponId, string? EmailCliente, string? NomeCliente,
    decimal Lordo, decimal Totale, decimal Base, string Valuta, string Stato, bool Ricorrente, DateTime? PagataIl, DateTime? CreataIl,
    IReadOnlyList<RigaVendita> Righe, IReadOnlyList<PeriodoCommissione> Periodi, IReadOnlyList<AttribuzioneAbbonamento> Attribuzioni,
    AttribuzioneManuale? AttribuzioneManuale, string? AbbonamentoStripe = null, string? PagamentoStripe = null, bool ViaLink = false);

/// <summary>
/// Vendita registrata nel portale: un ordine WooCommerce o un pagamento Stripe con un coupon partner o un'attribuzione
/// manuale. Le commissioni si calcolano da qui. I rimborsi Stripe sono un dato della vendita che cambiano solo gli eventi di
/// rimborso (anomalia A1): la sincronizzazione aggiorna il resto ma non li tocca.
/// </summary>
public sealed class Vendita : Entity
{
    private static readonly HashSet<string> PagabiliWoo = ["processing", "completed"];
    private static readonly HashSet<string> PagabiliStripe = ["paid", "complete", "succeeded"];
    private static readonly HashSet<string> Chiusi = ["refunded", "cancelled", "failed", "trash"];

    public Piattaforma Piattaforma { get; private set; }
    public string IdEsterno { get; private set; } = "";
    /// <summary>Il collaboratore a cui va la vendita: proprietario del coupon o principale dell'attribuzione manuale.</summary>
    public Guid? CollaboratoreId { get; private set; }
    public Guid? CouponId { get; private set; }
    public string? EmailCliente { get; private set; }
    public string? NomeCliente { get; private set; }
    /// <summary>Totale prima degli sconti.</summary>
    public decimal Lordo { get; private set; }
    /// <summary>Totale pagato, con IVA e spedizione.</summary>
    public decimal Totale { get; private set; }
    /// <summary>Base delle regole a percentuale: dopo lo sconto, senza IVA e senza spedizione (anomalia A3).</summary>
    public decimal Base { get; private set; }
    public string Valuta { get; private set; } = "EUR";
    /// <summary>Stato sulla piattaforma (<c>processing</c>, <c>completed</c>, <c>paid</c>…).</summary>
    public string Stato { get; private set; } = "";
    public bool Ricorrente { get; private set; }
    public DateTime? PagataIl { get; private set; }
    /// <summary>Creazione dell'ordine o del pagamento sulla piattaforma.</summary>
    public DateTime? CreataIl { get; private set; }
    public List<RigaVendita> Righe { get; private set; } = [];
    public List<PeriodoCommissione> Periodi { get; private set; } = [];
    public List<AttribuzioneAbbonamento> Attribuzioni { get; private set; } = [];
    public AttribuzioneManuale? AttribuzioneManuale { get; private set; }
    public string? AbbonamentoStripe { get; private set; }
    public string? PagamentoStripe { get; private set; }
    /// <summary>Attribuita dal link di tracciamento del collaboratore (ordine senza coupon partner), con il suo coupon.</summary>
    public bool ViaLink { get; private set; }
    /// <summary>Importo addebitato e rimborsato in centesimi (solo Stripe, dagli eventi di rimborso).</summary>
    public long CentesimiAddebitati { get; private set; }
    public long CentesimiRimborsati { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Vendita() { }

    public Vendita(DatiVendita d, DateTime adesso)
    {
        Piattaforma = d.Piattaforma;
        IdEsterno = Guard.Testo(d.IdEsterno, "Id della vendita", 255);
        CreatoIl = adesso;
        Applica(d, adesso);
    }

    /// <summary>Nuovi dati dalla piattaforma: i rimborsi restano (A1) e le decorrenze già note non si perdono.</summary>
    public void Aggiorna(DatiVendita d, DateTime adesso)
    {
        if (d.Piattaforma != Piattaforma || d.IdEsterno != IdEsterno) throw new DomainException("La vendita non corrisponde.");
        var periodi = d.Piattaforma == Piattaforma.WooCommerce ? ConservaPeriodiNoti(d.Periodi, d.Righe, Periodi) : d.Periodi.ToList();
        Applica(d with { Periodi = periodi }, adesso);
    }

    private void Applica(DatiVendita d, DateTime adesso)
    {
        CollaboratoreId = d.CollaboratoreId;
        CouponId = d.CouponId;
        EmailCliente = Corto(d.EmailCliente?.Trim().ToLowerInvariant(), 320);
        NomeCliente = Corto(d.NomeCliente?.Trim(), 180);
        Lordo = Math.Round(d.Lordo, 2);
        Totale = Math.Round(d.Totale, 2);
        Base = Math.Round(d.Base, 2);
        Valuta = (d.Valuta ?? "EUR").Trim().ToUpperInvariant();
        Stato = Guard.Testo(d.Stato, "Stato della vendita", 60);
        Ricorrente = d.Ricorrente;
        PagataIl = d.PagataIl;
        CreataIl = d.CreataIl;
        Righe = d.Righe.ToList();
        Periodi = d.Periodi.ToList();
        Attribuzioni = d.Attribuzioni.ToList();
        AttribuzioneManuale = d.AttribuzioneManuale;
        ViaLink = d.ViaLink;
        AbbonamentoStripe = d.AbbonamentoStripe ?? AbbonamentoStripe;
        PagamentoStripe = d.PagamentoStripe ?? PagamentoStripe;
        AggiornatoIl = adesso;
    }

    /// <summary>Il coupon passa a un altro collaboratore: la vendita va al nuovo proprietario (ricalcolo del coupon).</summary>
    public void AssegnaCollaboratore(Guid? collaboratoreId, DateTime adesso) { CollaboratoreId = collaboratoreId; AggiornatoIl = adesso; }

    /// <summary>
    /// Rimborso Stripe (<c>charge.refunded</c>): l'importo rimborsato è cumulato e non torna mai indietro, così un evento
    /// ripetuto o arrivato in ritardo non cambia nulla. Restituisce la quota rimborsata in tutto e quella nuova di questo evento.
    /// </summary>
    public (decimal Cumulata, decimal Nuova) RegistraRimborso(long centesimiAddebitati, long centesimiRimborsati, DateTime adesso)
    {
        if (centesimiAddebitati <= 0 || centesimiRimborsati <= 0) return (QuotaRimborsata, 0);
        var prima = CentesimiAddebitati > 0 ? QuotaRimborsata : 0;
        CentesimiAddebitati = Math.Max(CentesimiAddebitati, centesimiAddebitati);
        CentesimiRimborsati = Math.Max(CentesimiRimborsati, centesimiRimborsati);
        AggiornatoIl = adesso;
        return (QuotaRimborsata, Math.Max(0, QuotaRimborsata - prima));
    }

    /// <summary>Quota rimborsata (da 0 a 1).</summary>
    public decimal QuotaRimborsata => CentesimiAddebitati > 0 ? Math.Min(1m, CentesimiRimborsati / (decimal)CentesimiAddebitati) : 0;

    /// <summary>Data di competenza: pagamento, poi creazione sulla piattaforma, poi registrazione nel portale.</summary>
    public DateTime DataCompetenza => PagataIl ?? CreataIl ?? CreatoIl;

    /// <summary>Stato che genera commissioni (WooCommerce in lavorazione o completato, Stripe pagato).</summary>
    public bool Pagabile => (Piattaforma == Piattaforma.WooCommerce ? PagabiliWoo : PagabiliStripe).Contains(Stato);

    /// <summary>Rimborsata, annullata, fallita o cestinata: le commissioni si annullano o si stornano.</summary>
    public bool Chiusa => Chiusi.Contains(Stato);

    public static string NomeStato(Piattaforma p, string stato) => (p, stato) switch
    {
        (_, "processing") => "In lavorazione",
        (_, "completed") => "Completato",
        (_, "on-hold") => "In sospeso",
        (_, "pending") => "In attesa di pagamento",
        (_, "refunded") => "Rimborsato",
        (_, "cancelled") => "Annullato",
        (_, "failed") => "Fallito",
        (_, "trash") => "Cestinato",
        (Piattaforma.Stripe, "paid" or "complete" or "succeeded") => "Pagato",
        (Piattaforma.Stripe, "unpaid" or "open") => "Non pagato",
        _ => stato,
    };

    /// <summary>
    /// Le decorrenze già verificate non si perdono con un webhook successivo senza decorrenza (<c>preserveKnownPeriods</c>):
    /// per una riga senza periodo si riprende quello già noto con lo stesso prodotto, mesi e inizio, se è uno solo.
    /// </summary>
    public static List<PeriodoCommissione> ConservaPeriodiNoti(IReadOnlyList<PeriodoCommissione> nuovi, IReadOnlyList<RigaVendita> righe,
        IReadOnlyList<PeriodoCommissione> precedenti)
    {
        var noti = precedenti.Where(p => p.PeriodoIl.Length > 0 && righe.Any(r => r.ProdottoId == p.ProdottoId && r.VarianteId == p.VarianteId)).ToList();
        if (nuovi.Count == 0) return noti;
        return nuovi.Select(p =>
        {
            if (p.PeriodoIl.Length > 0) return p;
            var uguali = noti.Where(n => n.ProdottoId == p.ProdottoId && n.VarianteId == p.VarianteId && n.Mesi == p.Mesi && StessoIstante(n.InizioIl, p.InizioIl)).ToList();
            return uguali.Count == 1 ? uguali[0] : p;
        }).ToList();
    }

    private static bool StessoIstante(string a, string b) =>
        DateTime.TryParse(a, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var x)
        && DateTime.TryParse(b, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var y)
        && x == y;

    private static string? Corto(string? t, int massimo) => string.IsNullOrEmpty(t) ? null : t.Length > massimo ? t[..massimo] : t;

    /// <summary>
    /// Base A3 riletta dalla piattaforma: serve al ricalcolo controllato dopo l'importazione, per le vendite Stripe la cui
    /// fotografia nel vecchio portale non aveva l'IVA.
    /// </summary>
    public void CorreggiBase(decimal baseImponibile, DateTime adesso)
    {
        if (baseImponibile < 0) throw new DomainException("Base non valida.");
        Base = Math.Round(baseImponibile, 2);
        AggiornatoIl = adesso;
    }

    /// <summary>Vendita importata dal vecchio portale, con il suo Id e i rimborsi già registrati.</summary>
    public static Vendita Importata(Guid id, DatiVendita dati, long centesimiAddebitati, long centesimiRimborsati, DateTime creatoIl, DateTime aggiornatoIl)
    {
        var v = new Vendita(dati, creatoIl) { Id = id, CentesimiAddebitati = centesimiAddebitati, CentesimiRimborsati = centesimiRimborsati };
        v.AggiornatoIl = aggiornatoIl;
        return v;
    }
}
