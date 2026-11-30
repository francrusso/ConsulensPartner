using CP.Domain.Common;

namespace CP.Domain.Campagne;

/// <summary>Prodotti di prova per regime, apertura P.IVA e piani acquistabili dopo la prova (id WooCommerce).</summary>
public sealed record ProdottiProva(int Forfettario, int Semplificato, int Ordinario);

public sealed record ConfigurazioneCampagna(ProdottiProva ProdottiProva, int ProdottoApertura, IReadOnlyList<int> ProdottiAnnuali)
{
    /// <summary>Valori dell'offerta Revolut attuale, proposti per una campagna nuova.</summary>
    public static readonly ConfigurazioneCampagna Predefinita = new(new ProdottiProva(43109, 43110, 43111), 43112, [6641, 34129, 35143]);

    /// <summary>Come <c>parseCampaignConfig</c>: tre prove distinte, l'apertura e almeno un piano, tutti diversi e positivi.</summary>
    public static ConfigurazioneCampagna Crea(int forfettario, int semplificato, int ordinario, int apertura, IReadOnlyList<int> annuali)
    {
        int[] ids = [forfettario, semplificato, ordinario, apertura, .. annuali];
        if (annuali.Count == 0 || ids.Length > 104 || ids.Any(id => id <= 0) || ids.Distinct().Count() != ids.Length)
            throw new DomainException("Indica tre prodotti prova distinti, il prodotto apertura e almeno un prodotto annuale, senza sovrapposizioni.");
        return new ConfigurazioneCampagna(new ProdottiProva(forfettario, semplificato, ordinario), apertura, annuali.ToList());
    }
}

/// <summary>Cosa si fa con un'operazione: modifica dei dati, attiva, disattiva, elimina o ripristina.</summary>
public enum AzioneCampagna { Modifica, Attiva, Disattiva, Elimina, Ripristina }

public enum AmbitoCampagna { Campagna, Lotto, Codice }

/// <summary>
/// I valori che un'operazione cambia, con la revisione nuova. Si applicano nel portale solo dopo che WooCommerce li ha
/// confermati. Valori null = invariati (le scadenze e le eliminazioni hanno un indicatore a parte, perché null è un valore).
/// </summary>
public sealed record Modifica(
    int Revisione, string? Nome = null, string? Nota = null, ConfigurazioneCampagna? Configurazione = null,
    bool CambiaScadenza = false, DateTime? ScadeIl = null, bool? ScadenzaPersonalizzata = null, bool? Attivo = null,
    bool CambiaEliminazione = false, DateTime? EliminatoIl = null);

/// <summary>Dati di una modifica dal form (campagna: nome e configurazione; lotto: nome e scadenza; codice: nota e scadenza).</summary>
public sealed record DatiModifica(string? Nome = null, string? Nota = null, ConfigurazioneCampagna? Configurazione = null,
    bool CambiaScadenza = false, DateTime? ScadeIl = null);

/// <summary>Campagna, lotto e codice hanno lo stesso ciclo di vita: attivo, disattivato, eliminato (ripristinabile).</summary>
public abstract class ElementoCampagna : Entity
{
    public bool Attivo { get; protected set; } = true;
    public DateTime? EliminatoIl { get; protected set; }
    /// <summary>Cresce a ogni modifica confermata: WooCommerce rifiuta una revisione vecchia.</summary>
    public int Revisione { get; protected set; }
    public DateTime CreatoIl { get; protected set; }
    public DateTime AggiornatoIl { get; protected set; }

    public abstract AmbitoCampagna Ambito { get; }

    public bool Eliminato => EliminatoIl is not null;

    /// <summary>La modifica da mandare a WooCommerce (<c>manageCampaign</c>), con i controlli del vecchio portale.</summary>
    public Modifica PreparaModifica(AzioneCampagna azione, DatiModifica? dati, DateTime adesso)
    {
        var revisione = Revisione + 1;
        switch (azione)
        {
            case AzioneCampagna.Modifica:
                if (Eliminato) throw new DomainException("Ripristina prima l'elemento eliminato.");
                return PreparaDati(dati ?? throw new DomainException("Modifica non valida."), revisione);
            case AzioneCampagna.Elimina:
                return new Modifica(revisione, Attivo: false, CambiaEliminazione: true, EliminatoIl: adesso);
            case AzioneCampagna.Ripristina:
                return new Modifica(revisione, Attivo: false, CambiaEliminazione: true, EliminatoIl: null);
            default:
                if (Eliminato) throw new DomainException("Ripristina prima l'elemento.");
                return new Modifica(revisione, Attivo: azione == AzioneCampagna.Attiva);
        }
    }

    protected abstract Modifica PreparaDati(DatiModifica d, int revisione);

    /// <summary>WooCommerce ha confermato: la modifica vale anche nel portale.</summary>
    public void Applica(Modifica m, DateTime adesso)
    {
        Revisione = m.Revisione;
        if (m.Attivo is { } attivo) Attivo = attivo;
        if (m.CambiaEliminazione) EliminatoIl = m.EliminatoIl;
        ApplicaDati(m);
        AggiornatoIl = adesso;
    }

    protected abstract void ApplicaDati(Modifica m);

    protected static string Testo(string? valore, int massimo, string campo, bool obbligatorio)
    {
        var t = (valore ?? "").Trim();
        if ((obbligatorio && t.Length == 0) || t.Length > massimo) throw new DomainException($"{campo} non valido.");
        return t;
    }
}

/// <summary>
/// Campagna partner (oggi Revolut): un partner, i prodotti dell'offerta e i lotti di codici. Le modifiche passano da
/// WooCommerce prima di valere (coda delle operazioni); il partner non cambia.
/// </summary>
public sealed class Campagna : ElementoCampagna
{
    public const int LunghezzaNome = 180;

    public Guid PartnerId { get; private set; }
    public string Nome { get; private set; } = "";
    public ConfigurazioneCampagna Configurazione { get; private set; } = ConfigurazioneCampagna.Predefinita;

    public override AmbitoCampagna Ambito => AmbitoCampagna.Campagna;

    private Campagna() { }

    public Campagna(Guid partnerId, string nome, ConfigurazioneCampagna configurazione, DateTime adesso)
    {
        PartnerId = partnerId;
        Nome = Testo(nome, LunghezzaNome, "Nome campagna", true);
        Configurazione = configurazione;
        CreatoIl = adesso;
        AggiornatoIl = adesso;
    }

    public bool Utilizzabile => Attivo && !Eliminato;

    protected override Modifica PreparaDati(DatiModifica d, int revisione) =>
        new(revisione, Nome: Testo(d.Nome, LunghezzaNome, "Nome", true), Configurazione: d.Configurazione ?? throw new DomainException("Configurazione non valida."));

    protected override void ApplicaDati(Modifica m)
    {
        if (m.Nome is { } nome) Nome = nome;
        if (m.Configurazione is { } c) Configurazione = c;
    }

    public static Campagna Importata(Guid id, Guid partnerId, string nome, ConfigurazioneCampagna config, bool attiva, DateTime? eliminataIl,
        int revisione, DateTime creatoIl, DateTime aggiornatoIl) =>
        new(partnerId, nome, config, creatoIl) { Id = id, Attivo = attiva, EliminatoIl = eliminataIl, Revisione = revisione, AggiornatoIl = aggiornatoIl };
}

public enum StatoSincronizzazioneLotto { DaSincronizzare, Sincronizzato, Errore }

/// <summary>Un gruppo di codici (al massimo 500) di un piano, con scadenza di attivazione facoltativa.</summary>
public sealed class LottoCodici : ElementoCampagna
{
    public const int LunghezzaNome = 180;

    public Guid CampagnaId { get; private set; }
    public Guid? ConsegnaId { get; private set; }
    public FasciaBeneficio Fascia { get; private set; }
    /// <summary>Null per i lotti precedenti ai piani (solo fascia).</summary>
    public PianoRevolut? Piano { get; private set; }
    public string Nome { get; private set; } = "";
    public int Quantita { get; private set; }
    public DateTime? ScadeIl { get; private set; }
    public StatoSincronizzazioneLotto Sincronizzazione { get; private set; }
    public DateTime? SincronizzatoIl { get; private set; }

    public override AmbitoCampagna Ambito => AmbitoCampagna.Lotto;

    private LottoCodici() { }

    public LottoCodici(Guid campagnaId, Guid? consegnaId, PianoRevolut piano, int quantita, string? nome, DateTime? scadeIl, DateTime adesso)
    {
        if (quantita is < 1 or > CodiciCampagna.MassimoLotto) throw new DomainException($"Un lotto ha da 1 a {CodiciCampagna.MassimoLotto} codici.");
        CampagnaId = campagnaId;
        ConsegnaId = consegnaId;
        Piano = piano;
        Fascia = piano.Fascia();
        Quantita = quantita;
        Nome = Testo(nome, LunghezzaNome, "Nome lotto", false);
        ScadeIl = scadeIl;
        Sincronizzazione = StatoSincronizzazioneLotto.DaSincronizzare;
        CreatoIl = adesso;
        AggiornatoIl = adesso;
    }

    public void Sincronizzato(DateTime adesso) { Sincronizzazione = StatoSincronizzazioneLotto.Sincronizzato; SincronizzatoIl = adesso; AggiornatoIl = adesso; }
    public void ErroreSincronizzazione(DateTime adesso) { Sincronizzazione = StatoSincronizzazioneLotto.Errore; AggiornatoIl = adesso; }
    public void UtilizziAggiornati(DateTime adesso) { SincronizzatoIl = adesso; AggiornatoIl = adesso; }

    protected override Modifica PreparaDati(DatiModifica d, int revisione) =>
        new(revisione, Nome: Testo(d.Nome, LunghezzaNome, "Testo", false), CambiaScadenza: true, ScadeIl: d.ScadeIl);

    protected override void ApplicaDati(Modifica m)
    {
        if (m.Nome is { } nome) Nome = nome;
        if (m.CambiaScadenza) ScadeIl = m.ScadeIl;
    }

    public static LottoCodici Importato(Guid id, Guid campagnaId, Guid? consegnaId, FasciaBeneficio fascia, PianoRevolut? piano, string nome, int quantita,
        DateTime? scadeIl, bool attivo, DateTime? eliminatoIl, int revisione, StatoSincronizzazioneLotto sincronizzazione, DateTime? sincronizzatoIl,
        DateTime creatoIl, DateTime aggiornatoIl) => new()
    {
        Id = id, CampagnaId = campagnaId, ConsegnaId = consegnaId, Fascia = fascia, Piano = piano, Nome = nome, Quantita = quantita, ScadeIl = scadeIl,
        Attivo = attivo, EliminatoIl = eliminatoIl, Revisione = revisione, Sincronizzazione = sincronizzazione, SincronizzatoIl = sincronizzatoIl,
        CreatoIl = creatoIl, AggiornatoIl = aggiornatoIl,
    };
}

/// <summary>
/// Un codice della campagna. Il testo si conserva cifrato (si legge solo per copiarlo o esportarlo); WooCommerce conosce
/// solo l'impronta. L'utilizzo (ordine di prova, cliente, piano) lo gestisce il plugin: qui ne resta l'ultima lettura.
/// </summary>
/// <summary>Il tag "Revolut" del cliente che ha usato il codice (modalità nativa).</summary>
public enum StatoTagCliente { NonPrevisto, DaAssegnare, Assegnato }

public sealed class CodiceCampagna : ElementoCampagna
{
    public const int LunghezzaNota = 500;
    public const int LunghezzaErroreTag = 300;

    public Guid LottoId { get; private set; }
    public string Impronta { get; private set; } = "";
    public string Etichetta { get; private set; } = "";
    /// <summary>Testo del codice cifrato (Data Protection); null per i vecchi codici finché non si recupera il CSV.</summary>
    public string? CodiceProtetto { get; private set; }
    /// <summary>Fascia propria (solo vecchi codici); altrimenti vale quella del lotto.</summary>
    public FasciaBeneficio? Fascia { get; private set; }
    public DateTime? ScadeIl { get; private set; }
    /// <summary>La scadenza del codice prevale su quella del lotto.</summary>
    public bool ScadenzaPersonalizzata { get; private set; }
    public string Nota { get; private set; } = "";
    public UtilizzoCodice Utilizzo { get; private set; } = UtilizzoCodice.Vuoto;
    public DateTime? UtilizzoLettoIl { get; private set; }
    /// <summary>Senza PHP nostro (fase 10): il coupon nativo di WooCommerce che rappresenta il codice, una volta creato.</summary>
    public long? IdCouponWoo { get; private set; }
    /// <summary>
    /// Senza PHP nostro (fase 10): il tag "Revolut" del cliente su ActiveCampaign, che il portale assegna quando vede la prova
    /// confermata (col plugin lo assegna il plugin). Un errore si riprova con attese crescenti.
    /// </summary>
    public StatoTagCliente TagCliente { get; private set; }
    public int TentativiTag { get; private set; }
    public string? ErroreTag { get; private set; }
    public DateTime? ProssimoTentativoTag { get; private set; }
    public DateTime? TagAssegnatoIl { get; private set; }
    /// <summary>
    /// Senza PHP nostro: l'ultima risposta al questionario della landing con questo codice ("Apertura Partita IVA" o
    /// "Cambio commercialista", e il regime). Prima la portava l'ordine; ora la tiene il portale.
    /// </summary>
    public string? RichiestaQuestionario { get; private set; }
    public string? RegimeQuestionario { get; private set; }
    public DateTime? QuestionarioIl { get; private set; }

    public override AmbitoCampagna Ambito => AmbitoCampagna.Codice;

    private CodiceCampagna() { }

    public CodiceCampagna(Guid lottoId, string impronta, string etichetta, string codiceProtetto, DateTime adesso)
    {
        LottoId = lottoId;
        Impronta = impronta;
        Etichetta = etichetta;
        CodiceProtetto = codiceProtetto;
        CreatoIl = adesso;
        AggiornatoIl = adesso;
    }

    public bool Usato => Utilizzo.OrdineProvaId > 0;

    public void Recupera(string codiceProtetto, DateTime adesso) { CodiceProtetto = codiceProtetto; AggiornatoIl = adesso; }

    public void AggiornaUtilizzo(UtilizzoCodice utilizzo, DateTime adesso) { Utilizzo = utilizzo; UtilizzoLettoIl = adesso; }

    /// <summary>
    /// Utilizzo letto dal portale dagli ordini (modalità nativa): se la prova diventa confermata adesso, il tag del cliente va
    /// assegnato, una volta sola per codice (come l'evento di prova attivata del plugin). Le prove già confermate prima,
    /// per esempio quelle lette dal plugin, non lo chiedono di nuovo.
    /// </summary>
    public void AggiornaUtilizzoNativo(UtilizzoCodice utilizzo, DateTime adesso)
    {
        var prima = Utilizzo.ProvaConfermata;
        AggiornaUtilizzo(utilizzo, adesso);
        if (!prima && utilizzo.ProvaConfermata && TagCliente == StatoTagCliente.NonPrevisto)
        {
            TagCliente = StatoTagCliente.DaAssegnare;
            TentativiTag = 0;
            ErroreTag = null;
            ProssimoTentativoTag = adesso;
        }
    }

    public const string RichiestaApertura = "Apertura Partita IVA";
    public const string RichiestaCambio = "Cambio commercialista";

    public void RispostaQuestionario(bool apertura, string regime, DateTime adesso)
    {
        if (regime is not ("forfettario" or "semplificato" or "ordinario")) throw new DomainException("Regime non valido.");
        RichiestaQuestionario = apertura ? RichiestaApertura : RichiestaCambio;
        RegimeQuestionario = regime;
        QuestionarioIl = adesso;
    }

    public void TagRiuscito(DateTime adesso)
    {
        TagCliente = StatoTagCliente.Assegnato;
        TagAssegnatoIl = adesso;
        ErroreTag = null;
        ProssimoTentativoTag = null;
    }

    /// <summary>Come il plugin: si riprova dopo 2, 4, 8… minuti, al massimo dopo un giorno.</summary>
    public void TagFallito(string errore, DateTime adesso)
    {
        TentativiTag++;
        ErroreTag = errore.Length > LunghezzaErroreTag ? errore[..LunghezzaErroreTag] : errore;
        ProssimoTentativoTag = adesso.AddSeconds(Math.Min(86400, 60 * (1 << Math.Min(10, TentativiTag))));
    }

    /// <summary>La prova non è più confermata (per esempio rimborsata) prima che il tag partisse: non si assegna.</summary>
    public void TagAnnullato()
    {
        TagCliente = StatoTagCliente.NonPrevisto;
        ProssimoTentativoTag = null;
    }

    public void CollegaCouponWoo(long id, DateTime adesso)
    {
        if (id <= 0) throw new DomainException("Coupon WooCommerce non valido.");
        IdCouponWoo = id;
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Se il codice si può usare per una nuova prova: campagna, lotto e codice attivi e non eliminati, non revocato e non
    /// già usato. È quello che il coupon nativo deve rispecchiare.
    /// </summary>
    public bool Utilizzabile(LottoCodici lotto, Campagna campagna) =>
        campagna.Utilizzabile && lotto.Attivo && !lotto.Eliminato && Attivo && !Eliminato && !Utilizzo.Revocato;

    /// <summary>Scadenza che vale: la propria se personalizzata, altrimenti quella del lotto.</summary>
    public DateTime? ScadenzaEffettiva(LottoCodici lotto) => ScadenzaPersonalizzata ? ScadeIl : lotto.ScadeIl;

    /// <summary>Su un codice già usato si cambia solo la nota (la scadenza resta).</summary>
    protected override Modifica PreparaDati(DatiModifica d, int revisione) => Usato
        ? new Modifica(revisione, Nota: Testo(d.Nota, LunghezzaNota, "Nota", false))
        : new Modifica(revisione, Nota: Testo(d.Nota, LunghezzaNota, "Nota", false),
            CambiaScadenza: d.CambiaScadenza, ScadeIl: d.ScadeIl, ScadenzaPersonalizzata: d.CambiaScadenza ? true : null);

    protected override void ApplicaDati(Modifica m)
    {
        if (m.Nota is { } nota) Nota = nota;
        if (m.CambiaScadenza) ScadeIl = m.ScadeIl;
        if (m.ScadenzaPersonalizzata is { } p) ScadenzaPersonalizzata = p;
    }

    public static CodiceCampagna Importato(Guid id, Guid lottoId, string impronta, string etichetta, string? codiceProtetto, FasciaBeneficio? fascia,
        DateTime? scadeIl, bool personalizzata, string nota, bool attivo, DateTime? eliminatoIl, int revisione, UtilizzoCodice utilizzo,
        DateTime creatoIl, DateTime aggiornatoIl) => new()
    {
        Id = id, LottoId = lottoId, Impronta = impronta, Etichetta = etichetta, CodiceProtetto = codiceProtetto, Fascia = fascia, ScadeIl = scadeIl,
        ScadenzaPersonalizzata = personalizzata, Nota = nota, Attivo = attivo, EliminatoIl = eliminatoIl, Revisione = revisione, Utilizzo = utilizzo,
        CreatoIl = creatoIl, AggiornatoIl = aggiornatoIl,
    };
}

/// <summary>
/// Consegna di codici a Revolut con quantità per piano (anche più di 500): si genera e si sincronizza un blocco da 500
/// alla volta, ogni blocco è un lotto. Si può interrompere e riprendere senza ricreare nulla. L'id lo sceglie la pagina,
/// così un doppio invio non crea due consegne.
/// </summary>
public sealed class ConsegnaCodici : Entity
{
    public const int LunghezzaNome = 100;

    public Guid CampagnaId { get; private set; }
    public string Nome { get; private set; } = "";
    public Dictionary<PianoRevolut, int> Ripartizione { get; private set; } = [];
    public DateTime? ScadeIl { get; private set; }
    public DateTime CreatoIl { get; private set; }

    private ConsegnaCodici() { }

    public ConsegnaCodici(Guid id, Guid campagnaId, string nome, IReadOnlyDictionary<PianoRevolut, int> ripartizione, DateTime? scadeIl, DateTime adesso)
    {
        if (id == Guid.Empty) throw new DomainException("Identificativo consegna non valido.");
        Id = id;
        CampagnaId = campagnaId;
        var n = (nome ?? "").Trim();
        if (n.Length is 0 or > LunghezzaNome) throw new DomainException("Campagna o nome non valido.");
        Nome = n;
        Ripartizione = Valida(ripartizione);
        ScadeIl = scadeIl;
        CreatoIl = adesso;
    }

    public int Totale => Ripartizione.Values.Sum();

    /// <summary>Stessi dati: un secondo invio della stessa consegna è lo stesso, altrimenti l'id è già usato.</summary>
    public bool Uguale(Guid campagnaId, string nome, IReadOnlyDictionary<PianoRevolut, int> ripartizione, DateTime? scadeIl) =>
        campagnaId == CampagnaId && nome.Trim() == Nome && scadeIl == ScadeIl && PianiRevolut.Tutti.All(p => ripartizione.GetValueOrDefault(p) == Ripartizione.GetValueOrDefault(p));

    /// <summary>Quantità intere non negative per piano, almeno un codice in tutto (<c>parseRevolutAllocation</c>).</summary>
    public static Dictionary<PianoRevolut, int> Valida(IReadOnlyDictionary<PianoRevolut, int> ripartizione)
    {
        var r = PianiRevolut.Tutti.ToDictionary(p => p, p => ripartizione.GetValueOrDefault(p));
        if (r.Values.Any(q => q < 0) || r.Values.Sum(q => (long)q) is < 1 or > int.MaxValue)
            throw new DomainException("Indica quantità intere non negative e almeno un codice complessivo.");
        return r;
    }

    /// <summary>Il prossimo blocco da generare (<c>nextRevolutChunk</c>): i piani in ordine, al massimo 500 codici.</summary>
    public (PianoRevolut Piano, int Quantita)? ProssimoBlocco(IReadOnlyDictionary<PianoRevolut, int> generati)
    {
        foreach (var p in PianiRevolut.Tutti)
        {
            var g = generati.GetValueOrDefault(p);
            if (g < 0 || g > Ripartizione.GetValueOrDefault(p)) throw new DomainException("Avanzamento della consegna incoerente.");
        }
        foreach (var p in PianiRevolut.Tutti)
        {
            var mancanti = Ripartizione.GetValueOrDefault(p) - generati.GetValueOrDefault(p);
            if (mancanti > 0) return (p, Math.Min(CodiciCampagna.MassimoLotto, mancanti));
        }
        return null;
    }
}

public enum StatoOperazione { InAttesa, Completata, Fallita }

/// <summary>
/// Modifica di una campagna, di un lotto o di un codice in attesa della conferma di WooCommerce. Ce n'è al massimo una in
/// attesa per campagna (indice univoco): finché non è confermata non se ne fanno altre. WooCommerce la riconosce dal suo id,
/// quindi rimandarla non la applica due volte.
/// </summary>
public sealed class OperazioneCampagna : Entity
{
    public Guid CampagnaId { get; private set; }
    public Guid OggettoId { get; private set; }
    public AmbitoCampagna Ambito { get; private set; }
    public AzioneCampagna Azione { get; private set; }
    public Modifica Valori { get; private set; } = null!;
    public StatoOperazione Stato { get; private set; }
    public string? UltimoErrore { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private OperazioneCampagna() { }

    public OperazioneCampagna(Guid campagnaId, ElementoCampagna oggetto, AzioneCampagna azione, Modifica valori, DateTime adesso)
    {
        CampagnaId = campagnaId;
        OggettoId = oggetto.Id;
        Ambito = oggetto.Ambito;
        Azione = azione;
        Valori = valori;
        Stato = StatoOperazione.InAttesa;
        CreatoIl = adesso;
        AggiornatoIl = adesso;
    }

    public void Completata(DateTime adesso) { Stato = StatoOperazione.Completata; UltimoErrore = null; AggiornatoIl = adesso; }

    /// <summary>Rifiutata da WooCommerce (dati non validi o in conflitto): non si riprova.</summary>
    public void Fallita(string errore, DateTime adesso) { Stato = StatoOperazione.Fallita; UltimoErrore = Corto(errore); AggiornatoIl = adesso; }

    /// <summary>Esito incerto (WooCommerce non raggiungibile): resta in attesa e blocca le altre modifiche finché non si riprova.</summary>
    public void Incerta(string errore, DateTime adesso) { UltimoErrore = Corto(errore); AggiornatoIl = adesso; }

    private static string Corto(string t) => t.Length > 1000 ? t[..1000] : t;

    /// <summary>Operazione importata dal vecchio portale (<c>partner_campaign_operations</c>), con il suo Id e il suo esito.</summary>
    public static OperazioneCampagna Importata(Guid id, Guid campagnaId, Guid oggettoId, AmbitoCampagna ambito, AzioneCampagna azione,
        Modifica valori, StatoOperazione stato, string? ultimoErrore, DateTime creatoIl, DateTime aggiornatoIl) => new()
    {
        Id = id, CampagnaId = campagnaId, OggettoId = oggettoId, Ambito = ambito, Azione = azione, Valori = valori, Stato = stato,
        UltimoErrore = ultimoErrore is null ? null : Corto(ultimoErrore), CreatoIl = creatoIl, AggiornatoIl = aggiornatoIl,
    };
}

public static class NomiCampagne
{
    public static string Nome(this AzioneCampagna a) => a switch
    {
        AzioneCampagna.Modifica => "Modifica",
        AzioneCampagna.Attiva => "Riattiva",
        AzioneCampagna.Disattiva => "Disattiva",
        AzioneCampagna.Elimina => "Elimina",
        _ => "Ripristina",
    };

    public static string Nome(this AmbitoCampagna a) => a switch { AmbitoCampagna.Campagna => "campagna", AmbitoCampagna.Lotto => "lotto", _ => "codice" };

    public static string Nome(this StatoSincronizzazioneLotto s) => s switch
    {
        StatoSincronizzazioneLotto.Sincronizzato => "Sincronizzato",
        StatoSincronizzazioneLotto.Errore => "Errore",
        _ => "Da sincronizzare",
    };

    public static string StatoElemento(this ElementoCampagna e) => e.Eliminato ? "Eliminato" : e.Attivo ? "Attivo" : "Disattivato";
}
