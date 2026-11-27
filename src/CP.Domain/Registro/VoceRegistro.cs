using CP.Domain.Common;

namespace CP.Domain.Registro;

/// <summary>
/// Una modifica registrata nel registro attività: chi, quando, su cosa, com'era prima e com'è dopo.
/// Le voci non si modificano e non si cancellano. Prima e dopo sono fotografie in JSON, non dati da interrogare.
/// </summary>
public sealed class VoceRegistro : Entity
{
    public const int LunghezzaAzione = 120;
    public const int LunghezzaTipo = 80;

    public DateTime Data { get; private set; }
    /// <summary>Utente che ha fatto l'azione; null per le azioni automatiche (servizi in background, importazione).</summary>
    public string? AutoreId { get; private set; }
    /// <summary>Email dell'autore al momento dell'azione: resta leggibile anche se l'utente viene eliminato.</summary>
    public string? AutoreEmail { get; private set; }
    /// <summary>Codice dell'azione, come <c>utente.invitato</c>.</summary>
    public string Azione { get; private set; } = "";
    /// <summary>Tipo dell'oggetto modificato, come <c>utente</c>.</summary>
    public string TipoOggetto { get; private set; } = "";
    public string? OggettoId { get; private set; }
    public string? Prima { get; private set; }
    public string? Dopo { get; private set; }
    public string? Ip { get; private set; }

    private VoceRegistro() { }

    public VoceRegistro(DateTime data, string? autoreId, string? autoreEmail, string azione, string tipoOggetto,
        string? oggettoId, string? prima, string? dopo, string? ip)
    {
        if (data.Kind != DateTimeKind.Utc) throw new DomainException("La data della voce di registro deve essere in UTC.");
        Data = data;
        AutoreId = Guard.Facoltativo(autoreId);
        AutoreEmail = Guard.Facoltativo(autoreEmail);
        Azione = Guard.Testo(azione, "Azione", LunghezzaAzione);
        TipoOggetto = Guard.Testo(tipoOggetto, "Tipo", LunghezzaTipo);
        OggettoId = Guard.Facoltativo(oggettoId);
        Prima = prima;
        Dopo = dopo;
        Ip = Guard.Facoltativo(ip);
    }

    /// <summary>Voce importata dal vecchio portale, con il suo Id originale.</summary>
    public static VoceRegistro Importata(Guid id, DateTime data, string? autoreId, string? autoreEmail, string azione,
        string tipoOggetto, string? oggettoId, string? prima, string? dopo, string? ip) =>
        new(data, autoreId, autoreEmail, azione, tipoOggetto, oggettoId, prima, dopo, ip) { Id = id };
}
