using System.Text.RegularExpressions;
using CP.Domain.Common;

namespace CP.Domain.Contratti;

public enum StatoContratto { DaVisionare, InviatoPerFirma, FirmatoAttivo, Scaduto }

/// <summary>Come si rinnova un contratto ricorrente senza rinnovo tacito (informativo).</summary>
public enum ModalitaRinnovo { Manuale, Approvazione, Automatico }

public enum OrigineRinnovo { Automatico, Manuale }

/// <summary>Un rinnovo nello storico del contratto: la scadenza di prima e quella nuova.</summary>
public sealed record RinnovoContratto(DateTime ScadenzaPrecedente, DateTime NuovaScadenza, DateTime RinnovatoIl, OrigineRinnovo Origine);

/// <summary>
/// Contratto di un collaboratore. Un contratto firmato e attivo vuole una regola economica attiva e non può sovrapporsi
/// a un altro contratto attivo dello stesso collaboratore. Per il calcolo vale anche un contratto scaduto, per le vendite
/// fatte nel suo periodo. Con il rinnovo tacito, alla scadenza si aggiungono i mesi di rinnovo finché la scadenza supera oggi.
/// Le date sono istanti UTC, come nel vecchio portale (una data scelta nel calendario vale dalla mezzanotte UTC).
/// </summary>
public sealed partial class Contratto : Entity
{
    public const int LunghezzaNumero = 80;
    public const int LunghezzaTipo = 60;
    public static readonly IReadOnlyList<string> TipiProposti = ["Partnership", "Affiliazione", "Influencer / campagna"];

    public Guid CollaboratoreId { get; private set; }
    public Guid? RegolaEconomicaId { get; private set; }
    public string Numero { get; private set; } = "";
    public string Tipo { get; private set; } = "";
    public StatoContratto Stato { get; private set; }
    public bool Ricorrente { get; private set; }
    public DateTime DecorrenzaIl { get; private set; }
    public DateTime? ScadenzaIl { get; private set; }
    public bool RinnovoTacito { get; private set; }
    /// <summary>Mesi aggiunti a ogni rinnovo tacito (1-120).</summary>
    public int MesiRinnovo { get; private set; } = 12;
    public ModalitaRinnovo ModalitaRinnovo { get; private set; }
    public int GiorniPreavviso { get; private set; }
    public string? Termini { get; private set; }
    /// <summary>Chiave del PDF firmato nell'archivio.</summary>
    public string? FileFirmato { get; private set; }
    /// <summary>Data della prima attivazione (o del primo rinnovo tacito).</summary>
    public DateTime? FirmatoIl { get; private set; }
    public List<RinnovoContratto> StoricoRinnovi { get; private set; } = [];
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Contratto() { }

    public Contratto(Guid collaboratoreId, DatiContratto dati, DateTime adesso)
    {
        CollaboratoreId = collaboratoreId;
        CreatoIl = adesso;
        Aggiorna(dati, adesso);
    }

    /// <summary>
    /// Aggiorna i dati. Le regole che dipendono da altri oggetti (collaboratore attivo, regola attiva, sovrapposizioni)
    /// le controlla chi salva, con <see cref="ControllaAttivazione"/>.
    /// </summary>
    public void Aggiorna(DatiContratto d, DateTime adesso)
    {
        var numero = Guard.NotEmpty(d.Numero, "Numero").ToUpperInvariant();
        if (!NumeroValido().IsMatch(numero))
            throw new DomainException("Il numero del contratto può contenere solo lettere, numeri, punto, trattino, slash e underscore (2-80 caratteri).");
        var tipo = Guard.Testo(d.Tipo, "Tipo", LunghezzaTipo);
        if (d.DecorrenzaIl.Kind != DateTimeKind.Utc || d.ScadenzaIl is { Kind: not DateTimeKind.Utc })
            throw new DomainException("Le date del contratto devono essere in UTC.");
        if (d.ScadenzaIl is { } s && s < d.DecorrenzaIl) throw new DomainException("La scadenza non può precedere la decorrenza.");
        if (d.Stato == StatoContratto.Scaduto && d.ScadenzaIl is null) throw new DomainException("Indica la data di scadenza per un contratto scaduto.");
        var tacito = d.Ricorrente && d.RinnovoTacito;
        if (tacito && d.ScadenzaIl is null) throw new DomainException("Indica la prima scadenza per attivare il rinnovo tacito.");

        // Con il rinnovo tacito, spostare in avanti la scadenza a mano è un rinnovo manuale e finisce nello storico.
        if (tacito && ScadenzaIl is { } prima && d.ScadenzaIl is { } dopo && dopo > prima)
            StoricoRinnovi.Add(new RinnovoContratto(prima, dopo, adesso, OrigineRinnovo.Manuale));

        Numero = numero;
        Tipo = tipo;
        Stato = d.Stato;
        RegolaEconomicaId = d.RegolaEconomicaId;
        Ricorrente = d.Ricorrente;
        RinnovoTacito = tacito;
        MesiRinnovo = Math.Clamp(d.MesiRinnovo ?? 12, 1, 120);
        ModalitaRinnovo = tacito ? ModalitaRinnovo.Automatico : d.ModalitaRinnovo;
        GiorniPreavviso = Math.Max(0, d.GiorniPreavviso);
        DecorrenzaIl = d.DecorrenzaIl;
        ScadenzaIl = d.ScadenzaIl;
        Termini = Guard.Facoltativo(d.Termini);
        if ((Stato == StatoContratto.FirmatoAttivo || RinnovoTacito) && FirmatoIl is null) FirmatoIl = adesso;
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Regole per un contratto firmato e attivo: collaboratore attivo, regola economica attiva, nessuna sovrapposizione
    /// con un altro contratto attivo dello stesso collaboratore. Una regola indicata deve comunque essere attiva.
    /// </summary>
    public void ControllaAttivazione(bool collaboratoreAttivo, bool? regolaAttiva, IEnumerable<Contratto> altriDelCollaboratore)
    {
        if (RegolaEconomicaId is not null && regolaAttiva != true) throw new DomainException("Scegli una regola economica attiva.");
        if (Stato != StatoContratto.FirmatoAttivo) return;
        if (!collaboratoreAttivo) throw new DomainException("Riattiva il collaboratore prima di attivare il contratto.");
        if (RegolaEconomicaId is null) throw new DomainException("Associa una regola economica prima di attivare il contratto.");
        if (altriDelCollaboratore.Any(c => c.Id != Id && c.Stato == StatoContratto.FirmatoAttivo && SiSovrappone(c)))
            throw new DomainException("Esiste già un contratto attivo con date sovrapposte per questo collaboratore.");
    }

    private bool SiSovrappone(Contratto altro) =>
        altro.DecorrenzaIl <= (ScadenzaIl ?? DateTime.MaxValue) && (altro.ScadenzaIl is null || altro.ScadenzaIl >= DecorrenzaIl);

    /// <summary>Stato da mostrare: un contratto attivo con la scadenza passata appare scaduto.</summary>
    public StatoContratto StatoEffettivo(DateTime adesso) =>
        Stato == StatoContratto.FirmatoAttivo && ScadenzaIl is { } s && s < adesso ? StatoContratto.Scaduto : Stato;

    /// <summary>Vale per il calcolo alla data indicata: firmato e attivo o scaduto, con la data dentro il suo periodo.</summary>
    public bool ValeAl(DateTime data) =>
        Stato is StatoContratto.FirmatoAttivo or StatoContratto.Scaduto && DecorrenzaIl <= data && (ScadenzaIl is null || ScadenzaIl >= data);

    /// <summary>
    /// Rinnovo tacito: se la scadenza è passata, aggiunge i mesi di rinnovo (il giorno si ferma a fine mese, il 31/01 diventa
    /// il 28 o 29/02) finché la scadenza supera <paramref name="adesso"/>, e riporta il contratto ad attivo. Non fa nulla se
    /// un altro contratto attivo dello stesso collaboratore si sovrapporrebbe al periodo rinnovato. Restituisce i rinnovi fatti.
    /// </summary>
    public int RinnovaTacitamente(DateTime adesso, IEnumerable<Contratto> altriDelCollaboratore)
    {
        if (!RinnovoTacito || ScadenzaIl is not { } scadenza || scadenza > adesso
            || Stato is not (StatoContratto.FirmatoAttivo or StatoContratto.Scaduto)) return 0;

        var aggiunti = new List<RinnovoContratto>();
        var cursore = scadenza;
        while (cursore <= adesso)
        {
            var prossima = AggiungiMesi(cursore, MesiRinnovo);
            aggiunti.Add(new RinnovoContratto(cursore, prossima, adesso, OrigineRinnovo.Automatico));
            cursore = prossima;
        }
        var sovrapposto = altriDelCollaboratore.Any(c => c.Id != Id && c.Stato == StatoContratto.FirmatoAttivo
            && c.DecorrenzaIl <= cursore && (c.ScadenzaIl is null || c.ScadenzaIl >= scadenza));
        if (sovrapposto) return 0;

        ScadenzaIl = cursore;
        Stato = StatoContratto.FirmatoAttivo;
        FirmatoIl ??= adesso;
        StoricoRinnovi.AddRange(aggiunti);
        AggiornatoIl = adesso;
        return aggiunti.Count;
    }

    public void ImpostaFileFirmato(string? chiave, DateTime adesso) { FileFirmato = chiave; AggiornatoIl = adesso; }

    /// <summary>Aggiunge mesi tenendo l'ora e fermando il giorno all'ultimo del mese.</summary>
    public static DateTime AggiungiMesi(DateTime data, int mesi)
    {
        var primo = new DateTime(data.Year, data.Month, 1, data.Hour, data.Minute, data.Second, data.Kind).AddTicks(data.Ticks % TimeSpan.TicksPerSecond).AddMonths(mesi);
        return primo.AddDays(Math.Min(data.Day, DateTime.DaysInMonth(primo.Year, primo.Month)) - 1);
    }

    [GeneratedRegex("^[A-Z0-9][A-Z0-9._/-]{1,79}$")]
    private static partial Regex NumeroValido();

    /// <summary>Contratto importato dal vecchio portale, con Id, storico e data di firma originali.</summary>
    public static Contratto Importato(Guid id, Guid collaboratoreId, DatiContratto dati, string? fileFirmato, DateTime? firmatoIl,
        IEnumerable<RinnovoContratto> storico, DateTime creatoIl, DateTime aggiornatoIl)
    {
        var c = new Contratto { Id = id, CollaboratoreId = collaboratoreId, CreatoIl = creatoIl };
        c.Aggiorna(dati, creatoIl);
        c.FileFirmato = fileFirmato;
        c.FirmatoIl = firmatoIl;
        c.StoricoRinnovi = storico.ToList();
        c.AggiornatoIl = aggiornatoIl;
        return c;
    }
}

public sealed record DatiContratto(
    string Numero, string Tipo, StatoContratto Stato, Guid? RegolaEconomicaId, DateTime DecorrenzaIl, DateTime? ScadenzaIl,
    bool Ricorrente, bool RinnovoTacito, int? MesiRinnovo, ModalitaRinnovo ModalitaRinnovo, int GiorniPreavviso, string? Termini);

public static class NomiContratti
{
    public static string Nome(this StatoContratto s) => s switch
    {
        StatoContratto.DaVisionare => "Da visionare",
        StatoContratto.InviatoPerFirma => "Inviato per firma",
        StatoContratto.FirmatoAttivo => "Firmato / attivo",
        StatoContratto.Scaduto => "Scaduto",
        _ => s.ToString(),
    };

    public static string Nome(this ModalitaRinnovo m) => m switch
    {
        ModalitaRinnovo.Manuale => "Manuale",
        ModalitaRinnovo.Approvazione => "Con approvazione",
        ModalitaRinnovo.Automatico => "Automatico",
        _ => m.ToString(),
    };
}
