using CP.Domain.Collaboratori;
using CP.Domain.Common;

namespace CP.Domain.Lead;

public enum StatoLead { Ricevuta, Contattata, Qualificata, Acquisita, NonAcquisita }

/// <summary>Invio del contatto ad ActiveCampaign (contatto aggiornato e tag "leadCollaborazioni").</summary>
public enum StatoInvioLead { NonInviato, InAttesa, Inviato, NonRiuscito }

/// <summary>
/// Segnalazione di un potenziale cliente da parte di un collaboratore. Lo staff ne segue l'avanzamento commerciale con
/// lo stato e le note interne (che il collaboratore non vede). Il contatto va anche in ActiveCampaign.
/// </summary>
public sealed class Segnalazione : Entity
{
    public Guid CollaboratoreId { get; private set; }
    /// <summary>Coupon di segnalazione del collaboratore al momento dell'invio, se ne aveva uno.</summary>
    public Guid? CouponId { get; private set; }
    public string Nome { get; private set; } = "";
    public string Cognome { get; private set; } = "";
    public string Email { get; private set; } = "";
    public string? Telefono { get; private set; }
    public string? Azienda { get; private set; }
    public string? PartitaIva { get; private set; }
    public string Servizio { get; private set; } = "";
    public string? Note { get; private set; }
    public StatoLead Stato { get; private set; } = StatoLead.Ricevuta;
    public string? NoteInterne { get; private set; }
    public StatoInvioLead StatoInvio { get; private set; } = StatoInvioLead.NonInviato;
    public string? ErroreInvio { get; private set; }
    public DateTime? InviatoIl { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Segnalazione() { }

    public Segnalazione(Guid collaboratoreId, Guid? couponId, DatiSegnalazione d, DateTime adesso)
    {
        CollaboratoreId = collaboratoreId;
        CouponId = couponId;
        Nome = Guard.Testo(d.Nome, "Nome", 120);
        Cognome = Guard.Testo(d.Cognome, "Cognome", 120);
        Email = Collaboratore.NormalizzaEmail(d.Email);
        Telefono = Facoltativo(d.Telefono, "Telefono", 60);
        Azienda = Facoltativo(d.Azienda, "Azienda", 180);
        PartitaIva = Facoltativo(d.PartitaIva, "Partita IVA", 40)?.ToUpperInvariant();
        Servizio = Guard.Testo(d.Servizio, "Servizio di interesse", 180);
        Note = Facoltativo(d.Note, "Note", 5000);
        CreatoIl = adesso;
        AggiornatoIl = adesso;
    }

    public void AggiornaAvanzamento(StatoLead stato, string? noteInterne, DateTime adesso)
    {
        Stato = stato;
        NoteInterne = Facoltativo(noteInterne, "Note interne", 5000);
        AggiornatoIl = adesso;
    }

    public void InvioInAttesa(DateTime adesso) { StatoInvio = StatoInvioLead.InAttesa; ErroreInvio = null; AggiornatoIl = adesso; }
    public void InvioRiuscito(DateTime adesso) { StatoInvio = StatoInvioLead.Inviato; ErroreInvio = null; InviatoIl = adesso; AggiornatoIl = adesso; }

    public void InvioNonRiuscito(string errore, DateTime adesso)
    {
        StatoInvio = StatoInvioLead.NonRiuscito;
        ErroreInvio = errore.Length > 500 ? errore[..500] : errore;
        AggiornatoIl = adesso;
    }

    private static string? Facoltativo(string? testo, string campo, int massimo)
    {
        var t = Guard.Facoltativo(testo);
        return t is { Length: var n } && n > massimo ? throw new DomainException($"Il campo '{campo}' può avere al massimo {massimo} caratteri.") : t;
    }

    /// <summary>Segnalazione importata dal vecchio portale, con il suo Id e il suo stato.</summary>
    public static Segnalazione Importata(Guid id, Guid collaboratoreId, Guid? couponId, DatiSegnalazione dati, StatoLead stato,
        string? noteInterne, DateTime creatoIl, DateTime aggiornatoIl)
    {
        var s = new Segnalazione(collaboratoreId, couponId, dati, creatoIl) { Id = id, Stato = stato, NoteInterne = Guard.Facoltativo(noteInterne) };
        s.AggiornatoIl = aggiornatoIl;
        return s;
    }
}

public sealed record DatiSegnalazione(string Nome, string Cognome, string Email, string? Telefono, string? Azienda,
    string? PartitaIva, string Servizio, string? Note);

public static class NomiLead
{
    public static string Nome(this StatoLead s) => s switch
    {
        StatoLead.Ricevuta => "Ricevuta",
        StatoLead.Contattata => "Contattata",
        StatoLead.Qualificata => "Qualificata",
        StatoLead.Acquisita => "Acquisita",
        StatoLead.NonAcquisita => "Non acquisita",
        _ => s.ToString(),
    };

    public static string Nome(this StatoInvioLead s) => s switch
    {
        StatoInvioLead.NonInviato => "Non inviato",
        StatoInvioLead.InAttesa => "In attesa",
        StatoInvioLead.Inviato => "Contatto aggiornato, tag leadCollaborazioni applicato",
        StatoInvioLead.NonRiuscito => "Invio non riuscito",
        _ => s.ToString(),
    };

    /// <summary>Stato del vecchio portale (<c>submitted</c>, <c>contacted</c>…), per l'importazione.</summary>
    public static StatoLead? DaVecchioPortale(string stato) => stato switch
    {
        "submitted" => StatoLead.Ricevuta,
        "contacted" => StatoLead.Contattata,
        "qualified" => StatoLead.Qualificata,
        "won" => StatoLead.Acquisita,
        "lost" => StatoLead.NonAcquisita,
        _ => null,
    };
}
