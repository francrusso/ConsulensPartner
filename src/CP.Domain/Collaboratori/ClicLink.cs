using CP.Domain.Common;

namespace CP.Domain.Collaboratori;

/// <summary>
/// Clic su un link di tracciamento di un collaboratore, contati per giorno e destinazione. Non si salva nulla di chi
/// clicca: né indirizzo né cookie.
/// </summary>
public sealed class ClicLink : Entity
{
    public const int LunghezzaDestinazione = 40;

    public Guid CollaboratoreId { get; private set; }
    public string Destinazione { get; private set; } = "";
    /// <summary>Il giorno (UTC, ore 00:00).</summary>
    public DateTime Giorno { get; private set; }
    public int Clic { get; private set; }

    private ClicLink() { }

    public ClicLink(Guid collaboratoreId, string destinazione, DateTime adesso)
    {
        CollaboratoreId = collaboratoreId;
        Destinazione = Guard.Testo(destinazione, "Destinazione", LunghezzaDestinazione);
        Giorno = adesso.Date;
        Clic = 1;
    }
}
