using CP.Domain.Common;
using CP.Domain.Coupons;

namespace CP.Domain.Integrazioni;

/// <summary>Fin dove è arrivata la sincronizzazione di una risorsa (es. gli ordini WooCommerce).</summary>
public sealed class CursoreSincronizzazione : Entity
{
    public Piattaforma Piattaforma { get; private set; }
    public string Risorsa { get; private set; } = "";
    public DateTime Cursore { get; private set; }

    private CursoreSincronizzazione() { }

    public CursoreSincronizzazione(Piattaforma piattaforma, string risorsa, DateTime cursore)
    {
        Piattaforma = piattaforma;
        Risorsa = Guard.Testo(risorsa, "Risorsa", 80);
        Cursore = cursore;
    }

    public void Avanza(DateTime cursore) => Cursore = cursore;
}

/// <summary>
/// Un ordine o pagamento che la sincronizzazione non è riuscita a registrare: resta qui e si riprova alla sincronizzazione
/// successiva, invece di finire dietro il cursore (anomalia A6).
/// </summary>
public sealed class VenditaDaRiprovare : Entity
{
    public Piattaforma Piattaforma { get; private set; }
    public string IdEsterno { get; private set; } = "";
    public string Errore { get; private set; } = "";
    public int Tentativi { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime UltimoTentativoIl { get; private set; }

    private VenditaDaRiprovare() { }

    public VenditaDaRiprovare(Piattaforma piattaforma, string idEsterno, string errore, DateTime adesso)
    {
        Piattaforma = piattaforma;
        IdEsterno = Guard.Testo(idEsterno, "Id", 255);
        CreatoIl = adesso;
        Fallita(errore, adesso);
    }

    public void Fallita(string errore, DateTime adesso)
    {
        Errore = errore.Length > 1000 ? errore[..1000] : errore;
        Tentativi++;
        UltimoTentativoIl = adesso;
    }
}
