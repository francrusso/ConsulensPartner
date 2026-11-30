using CP.Domain.Common;
using CP.Domain.Coupons;

namespace CP.Domain.Integrazioni;

public enum StatoEvento
{
    /// <summary>Salvato, da elaborare.</summary>
    Ricevuto,
    Elaborato,
    /// <summary>L'elaborazione è fallita: si può riprovare.</summary>
    Errore,
    /// <summary>Ordine o pagamento arrivato con il motore sospeso (passaggio dal vecchio portale): si elabora dopo.</summary>
    InAttesaMotore,
    /// <summary>Tipo di evento che il portale non usa.</summary>
    Ignorato,
}

/// <summary>
/// Evento ricevuto da un webhook di WooCommerce o Stripe. Si salva subito, prima di elaborarlo: il webhook risponde
/// sempre in fretta e un errore di elaborazione non fa sospendere il webhook alla piattaforma. Lo stesso evento
/// (stessa piattaforma e stesso id) si salva una volta sola.
/// </summary>
public sealed class EventoWebhook : Entity
{
    public Piattaforma Piattaforma { get; private set; }
    public string IdEsterno { get; private set; } = "";
    public string Tipo { get; private set; } = "";
    /// <summary>
    /// Contenuto completo dell'evento, in JSON: serve a elaborarlo dopo (anche dal motore). Dopo l'elaborazione si
    /// svuota, come nel vecchio portale: gli ordini contengono dati dei clienti che il registro degli eventi non deve tenere.
    /// </summary>
    public string Payload { get; private set; } = "";
    public StatoEvento Stato { get; private set; }
    public int Tentativi { get; private set; }
    public string? UltimoErrore { get; private set; }
    public DateTime RicevutoIl { get; private set; }
    public DateTime? ElaboratoIl { get; private set; }

    private EventoWebhook() { }

    public EventoWebhook(Piattaforma piattaforma, string idEsterno, string tipo, string payload, DateTime adesso)
    {
        Piattaforma = piattaforma;
        IdEsterno = Guard.Testo(idEsterno, "Id evento", 255);
        Tipo = Guard.Testo(tipo, "Tipo evento", 160);
        Payload = payload;
        Stato = StatoEvento.Ricevuto;
        RicevutoIl = adesso;
    }

    public const string PayloadRimosso = "{}";

    public void Elaborato(DateTime adesso)
    {
        Stato = StatoEvento.Elaborato;
        Tentativi++;
        UltimoErrore = null;
        ElaboratoIl = adesso;
        Payload = PayloadRimosso;
    }

    public void InAttesaDelMotore() { Stato = StatoEvento.InAttesaMotore; }
    public void Ignorato(DateTime adesso) { Stato = StatoEvento.Ignorato; ElaboratoIl = adesso; Payload = PayloadRimosso; }

    public void Fallito(string errore)
    {
        Stato = StatoEvento.Errore;
        Tentativi++;
        UltimoErrore = errore.Length > 1000 ? errore[..1000] : errore;
    }

    /// <summary>Il motore è di nuovo attivo: un evento rimasto in attesa torna in coda.</summary>
    public void DaElaborare()
    {
        if (Stato != StatoEvento.InAttesaMotore) throw new DomainException("L'evento non è in attesa del motore.");
        Stato = StatoEvento.Ricevuto;
    }

    /// <summary>Rimette in coda un evento andato in errore.</summary>
    public void DaRiprovare()
    {
        if (Stato != StatoEvento.Errore) throw new DomainException("Si possono riprovare solo gli eventi andati in errore.");
        Stato = StatoEvento.Ricevuto;
    }
}

public static class NomiEventi
{
    public static string Nome(this StatoEvento s) => s switch
    {
        StatoEvento.Ricevuto => "In coda",
        StatoEvento.Elaborato => "Elaborato",
        StatoEvento.Errore => "Errore",
        StatoEvento.InAttesaMotore => "In attesa: motore sospeso",
        StatoEvento.Ignorato => "Non usato",
        _ => s.ToString(),
    };
}
