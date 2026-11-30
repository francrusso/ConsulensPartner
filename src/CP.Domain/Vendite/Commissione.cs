using CP.Domain.Common;
using CP.Domain.RegoleEconomiche;

namespace CP.Domain.Vendite;

/// <summary>In attesa di approvazione → da pagare → pagata; oppure annullata. Una pagata non torna indietro: si rettifica.</summary>
public enum StatoCommissione { InAttesa, DaPagare, Pagata, Annullata }

/// <summary>
/// Diretta al collaboratore della vendita, di rete a un superiore o a un associato, rettifica di una pagata, oppure
/// inserita a mano dallo staff (bonus, correzioni).
/// </summary>
public enum TipoCommissione { Diretta, Rete, Rettifica, Manuale }

/// <summary>Prima annualità, rinnovo, entrambi in righe diverse dello stesso ordine, o rettifica.</summary>
public enum FaseCommissione { Iniziale, Rinnovo, Mista, Rettifica }

/// <summary>Una riga del calcolo per prodotto: com'è nato l'importo di quel prodotto.</summary>
public sealed record RigaCalcolo(
    int ProdottoId, int? VarianteId, string Prodotto, int Quantita, decimal ImportoUnitario, ModoValore Modo, decimal Valore,
    FaseCommissione Fase, string Fonte, string? InizioIl, string? PeriodoIl, string? Fatturazione, decimal? MesiFatturazione);

/// <summary>Fotografia del calcolo, salvata con la commissione: la regola e i dati che hanno prodotto l'importo.</summary>
public sealed record DettaglioCalcolo(
    string? NomeRegola, TipoCalcolo? TipoCalcolo, FaseCommissione Fase, OrigineCliente? Origine, Guid? CollaboratoreOrigineId,
    IReadOnlyList<RigaCalcolo> Righe, decimal? Valore = null, decimal? ImportoOriginale = null, decimal? QuotaRimborsata = null,
    string? RiferimentoRimborso = null)
{
    public static DettaglioCalcolo Vuoto(FaseCommissione fase) => new(null, null, fase, null, null, []);
}

/// <summary>
/// Commissione (o retrocessione) di un collaboratore. Le automatiche le calcola e ricalcola il motore finché sono in attesa;
/// quelle create o corrette dallo staff sono manuali e il motore non le tocca più. Una commissione sospesa (anomalia A2:
/// l'ordine è tornato in sospeso) conserva il suo stato ma è esclusa da approvazioni e pagamenti e il partner non la vede.
/// </summary>
public sealed class Commissione : Entity
{
    public const int LunghezzaRiferimento = 180;

    public Guid? VenditaId { get; private set; }
    public Guid BeneficiarioId { get; private set; }
    public Guid? RegolaEconomicaId { get; private set; }
    public decimal Importo { get; private set; }
    public string Valuta { get; private set; } = "EUR";
    public StatoCommissione Stato { get; private set; }
    public TipoCommissione Tipo { get; private set; }
    public bool Sospesa { get; private set; }
    public bool Manuale { get; private set; }
    public string? Motivo { get; private set; }
    public DettaglioCalcolo? Dettaglio { get; private set; }
    /// <summary>Solo rettifiche: la commissione pagata che correggono e il riferimento dell'evento (una sola rettifica per evento).</summary>
    public Guid? StornoDiId { get; private set; }
    public string? RiferimentoStorno { get; private set; }
    public DateTime? PagataIl { get; private set; }
    public string? RiferimentoPagamento { get; private set; }
    public string? NotePagamento { get; private set; }
    public DateTime? EliminataIl { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Commissione() { }

    /// <summary>Commissione automatica calcolata dal motore, in attesa di approvazione.</summary>
    public static Commissione Calcolata(Guid venditaId, Guid beneficiarioId, Guid regolaId, decimal importo, string valuta, TipoCommissione tipo,
        string? motivo, DettaglioCalcolo dettaglio, DateTime adesso) => new()
    {
        VenditaId = venditaId, BeneficiarioId = beneficiarioId, RegolaEconomicaId = regolaId, Importo = Math.Round(importo, 2, MidpointRounding.AwayFromZero),
        Valuta = valuta, Stato = StatoCommissione.InAttesa, Tipo = tipo, Motivo = motivo, Dettaglio = dettaglio, CreatoIl = adesso, AggiornatoIl = adesso,
    };

    /// <summary>Il motore non la ricalcola: manuale, eliminata, già approvata o pagata.</summary>
    public bool Bloccata => Manuale || EliminataIl is not null || Stato is StatoCommissione.DaPagare or StatoCommissione.Pagata;

    public bool Automatica => !Manuale && EliminataIl is null;

    /// <summary>Nuovo importo dal motore: torna in attesa. Non vale per manuali, eliminate, approvate o pagate.</summary>
    public void AggiornaCalcolo(Guid regolaId, decimal importo, string valuta, string? motivo, DettaglioCalcolo dettaglio, DateTime adesso)
    {
        if (Bloccata) return;
        RegolaEconomicaId = regolaId;
        Importo = Math.Round(importo, 2, MidpointRounding.AwayFromZero);
        Valuta = valuta;
        Stato = StatoCommissione.InAttesa;
        Motivo = motivo;
        Dettaglio = dettaglio;
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Annulla una commissione automatica ancora in attesa (<c>cancelPendingAutomaticCommission</c>). Se il ricalcolo
    /// l'aveva già annullata, ne aggiorna solo il motivo, così lo staff vede perché non vale più.
    /// </summary>
    public void AnnullaSeInAttesa(string motivo, DateTime adesso)
    {
        if (!Automatica || Stato is not (StatoCommissione.InAttesa or StatoCommissione.Annullata)) return;
        Stato = StatoCommissione.Annullata;
        Motivo = motivo;
        AggiornatoIl = adesso;
    }

    /// <summary>Annullata dal ricalcolo prima di essere rifatta (ricalcoli di coupon, contratti, rete).</summary>
    public void AnnullaPerRicalcolo(DateTime adesso, bool ancheDaPagare = false)
    {
        if (!Automatica) return;
        if (Stato == StatoCommissione.InAttesa || (ancheDaPagare && Stato == StatoCommissione.DaPagare))
        {
            Stato = StatoCommissione.Annullata;
            AggiornatoIl = adesso;
        }
    }

    /// <summary>L'ordine è tornato in sospeso o in attesa di pagamento (A2): in attesa o approvata, resta com'è ma sospesa.</summary>
    public void Sospendi(DateTime adesso)
    {
        if (!Automatica || Sospesa || Stato is not (StatoCommissione.InAttesa or StatoCommissione.DaPagare)) return;
        Sospesa = true;
        AggiornatoIl = adesso;
    }

    /// <summary>L'ordine è di nuovo pagabile: la commissione riprende il suo stato, senza riapprovare.</summary>
    public void Riprendi(DateTime adesso)
    {
        if (!Sospesa) return;
        Sospesa = false;
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Rimborso o annullamento di una commissione non pagata: totale → annullata, parziale → importo ridotto, in attesa e
    /// da riesaminare. La base della riduzione è sempre l'importo calcolato prima di qualsiasi rimborso.
    /// </summary>
    public void RiduciPerRimborso(decimal quotaCumulata, string riferimento, string fonte, DateTime adesso)
    {
        if (!Automatica || Stato is StatoCommissione.Annullata or StatoCommissione.Pagata) return;
        var originale = ImportoOriginale;
        Sospesa = false;
        if (quotaCumulata >= 1)
        {
            Stato = StatoCommissione.Annullata;
            Motivo = $"Annullata automaticamente per {fonte}.";
        }
        else
        {
            Importo = Math.Round(Math.Max(0, originale * (1 - quotaCumulata)), 2, MidpointRounding.AwayFromZero);
            Stato = StatoCommissione.InAttesa;
            Motivo = $"Da riesaminare: {fonte}.";
        }
        Dettaglio = (Dettaglio ?? DettaglioCalcolo.Vuoto(FaseCommissione.Iniziale)) with
        {
            ImportoOriginale = originale, QuotaRimborsata = quotaCumulata, RiferimentoRimborso = riferimento,
        };
        AggiornatoIl = adesso;
    }

    /// <summary>L'importo calcolato prima di qualsiasi rimborso.</summary>
    public decimal ImportoOriginale => Dettaglio?.ImportoOriginale ?? Importo;

    /// <summary>Rettifica negativa di una commissione già pagata, per la quota rimborsata da questo evento.</summary>
    public static Commissione Rettifica(Commissione pagata, decimal quota, string riferimento, string fonte, DateTime adesso)
    {
        if (pagata.Stato != StatoCommissione.Pagata) throw new DomainException("Si rettificano solo le commissioni pagate.");
        return new Commissione
        {
            BeneficiarioId = pagata.BeneficiarioId, RegolaEconomicaId = pagata.RegolaEconomicaId,
            Importo = -Math.Round(Math.Abs(pagata.ImportoOriginale * quota), 2, MidpointRounding.AwayFromZero),
            Valuta = pagata.Valuta, Stato = StatoCommissione.InAttesa, Tipo = TipoCommissione.Rettifica, Manuale = true,
            Motivo = $"Rettifica automatica per {fonte}.", StornoDiId = pagata.Id, RiferimentoStorno = Corto(riferimento, 255),
            Dettaglio = DettaglioCalcolo.Vuoto(FaseCommissione.Rettifica) with { ImportoOriginale = pagata.ImportoOriginale, QuotaRimborsata = quota },
            CreatoIl = adesso, AggiornatoIl = adesso,
        };
    }

    public void Approva(DateTime adesso)
    {
        if (EliminataIl is not null || Stato != StatoCommissione.InAttesa) throw new DomainException("La commissione non è in attesa di approvazione.");
        if (Sospesa) throw new DomainException("La commissione è sospesa: l'ordine non è pagabile.");
        Stato = StatoCommissione.DaPagare;
        AggiornatoIl = adesso;
    }

    public void SegnaPagata(DateTime pagataIl, string riferimento, string? note, DateTime adesso)
    {
        if (EliminataIl is not null || Stato != StatoCommissione.DaPagare) throw new DomainException("La commissione non è pronta per il pagamento.");
        if (Sospesa) throw new DomainException("La commissione è sospesa: l'ordine non è pagabile.");
        Stato = StatoCommissione.Pagata;
        PagataIl = pagataIl;
        RiferimentoPagamento = Guard.Testo(riferimento, "Riferimento del pagamento", LunghezzaRiferimento);
        NotePagamento = Corto(Guard.Facoltativo(note), 1000);
        AggiornatoIl = adesso;
    }

    /// <summary>Commissione creata dallo staff (bonus, correzioni, rettifiche a mano).</summary>
    public static Commissione Nuova(DatiCommissioneManuale d, DateTime adesso)
    {
        var c = new Commissione { CreatoIl = adesso, VenditaId = d.VenditaId, Tipo = TipoCommissione.Manuale };
        c.ModificaManuale(d, adesso);
        return c;
    }

    /// <summary>
    /// Modifica dello staff: da qui la commissione è manuale e i ricalcoli non la toccano più. Una pagata vuole data e
    /// riferimento del pagamento. Una commissione eliminata torna visibile.
    /// </summary>
    public void ModificaManuale(DatiCommissioneManuale d, DateTime adesso)
    {
        if (d.Importo == 0) throw new DomainException("Inserisci un importo diverso da zero.");
        var valuta = (d.Valuta ?? "EUR").Trim().ToUpperInvariant();
        if (valuta.Length != 3 || !valuta.All(char.IsAsciiLetterUpper)) throw new DomainException("Valuta non valida.");
        var pagataIl = d.Stato == StatoCommissione.Pagata ? d.PagataIl ?? PagataIl : null;
        var riferimento = d.Stato == StatoCommissione.Pagata ? Guard.Facoltativo(d.RiferimentoPagamento) ?? RiferimentoPagamento : null;
        if (d.Stato == StatoCommissione.Pagata && (pagataIl is null || riferimento is null))
            throw new DomainException("Per una commissione pagata indica data e riferimento del pagamento.");
        if (riferimento?.Length > LunghezzaRiferimento) throw new DomainException($"Il riferimento può avere al massimo {LunghezzaRiferimento} caratteri.");
        if (VenditaId != d.VenditaId) throw new DomainException("La vendita di una commissione non si cambia.");
        BeneficiarioId = d.BeneficiarioId;
        RegolaEconomicaId = d.RegolaEconomicaId;
        Importo = Math.Round(d.Importo, 2, MidpointRounding.AwayFromZero);
        Valuta = valuta;
        Stato = d.Stato;
        Sospesa = false; // lo staff ha deciso: la sospensione dell'ordine non vale più per questa commissione
        Motivo = Corto(Guard.Facoltativo(d.Motivo), 2000);
        Manuale = true;
        PagataIl = pagataIl;
        RiferimentoPagamento = riferimento;
        NotePagamento = d.Stato == StatoCommissione.Pagata ? Corto(Guard.Facoltativo(d.NotePagamento), 1000) ?? NotePagamento : null;
        EliminataIl = null;
        AggiornatoIl = adesso;
    }

    /// <summary>Eliminazione (logica): annullata e nascosta. Una pagata non si elimina, si rettifica.</summary>
    public void Elimina(DateTime adesso)
    {
        if (EliminataIl is not null) return;
        if (Stato == StatoCommissione.Pagata) throw new DomainException("Una commissione pagata non può essere eliminata. Registra una rettifica a storno.");
        Stato = StatoCommissione.Annullata;
        Manuale = true;
        Sospesa = false;
        EliminataIl = adesso;
        AggiornatoIl = adesso;
    }

    private static string? Corto(string? t, int massimo) => t is null ? null : t.Length > massimo ? t[..massimo] : t;

    /// <summary>Commissione importata dal vecchio portale, con tutti i suoi dati.</summary>
    public static Commissione Importata(Guid id, Guid? venditaId, Guid beneficiarioId, Guid? regolaId, decimal importo, string valuta,
        StatoCommissione stato, TipoCommissione tipo, bool manuale, string? motivo, DettaglioCalcolo? dettaglio, Guid? stornoDi,
        string? riferimentoStorno, DateTime? pagataIl, string? riferimentoPagamento, string? notePagamento, DateTime? eliminataIl,
        DateTime creatoIl, DateTime aggiornatoIl) => new()
    {
        Id = id, VenditaId = venditaId, BeneficiarioId = beneficiarioId, RegolaEconomicaId = regolaId, Importo = importo, Valuta = valuta,
        Stato = stato, Tipo = tipo, Manuale = manuale, Motivo = motivo, Dettaglio = dettaglio, StornoDiId = stornoDi,
        RiferimentoStorno = riferimentoStorno, PagataIl = pagataIl, RiferimentoPagamento = riferimentoPagamento, NotePagamento = notePagamento,
        EliminataIl = eliminataIl, CreatoIl = creatoIl, AggiornatoIl = aggiornatoIl,
    };
}

/// <summary>Dati di una commissione dal form dello staff.</summary>
public sealed record DatiCommissioneManuale(
    Guid BeneficiarioId, Guid? VenditaId, Guid? RegolaEconomicaId, decimal Importo, string? Valuta, StatoCommissione Stato, string? Motivo,
    DateTime? PagataIl, string? RiferimentoPagamento, string? NotePagamento);

public static class NomiCommissioni
{
    public static string Nome(this StatoCommissione s) => s switch
    {
        StatoCommissione.InAttesa => "In attesa",
        StatoCommissione.DaPagare => "Da pagare",
        StatoCommissione.Pagata => "Pagata",
        StatoCommissione.Annullata => "Annullata",
        _ => s.ToString(),
    };

    public static string Nome(this TipoCommissione t) => t switch
    {
        TipoCommissione.Diretta => "Diretta",
        TipoCommissione.Rete => "Rete",
        TipoCommissione.Rettifica => "Rettifica",
        TipoCommissione.Manuale => "Manuale",
        _ => t.ToString(),
    };

    public static string Nome(this FaseCommissione f) => f switch
    {
        FaseCommissione.Iniziale => "Prima annualità",
        FaseCommissione.Rinnovo => "Rinnovo",
        FaseCommissione.Mista => "Prima annualità e rinnovo",
        FaseCommissione.Rettifica => "Rettifica",
        _ => f.ToString(),
    };

    public static string Nome(this OrigineCliente o) => o == OrigineCliente.Lead ? "Lead segnalato" : "Cliente diretto";

    /// <summary>Stato del vecchio portale (<c>pending</c>, <c>payable</c>…), per l'importazione.</summary>
    public static StatoCommissione? DaVecchioPortale(string stato) => stato switch
    {
        "pending" => StatoCommissione.InAttesa,
        "payable" => StatoCommissione.DaPagare,
        "paid" => StatoCommissione.Pagata,
        "cancelled" => StatoCommissione.Annullata,
        _ => null,
    };
}
