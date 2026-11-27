using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using CP.Domain.Registro;
using CP.Infrastructure.Persistence;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Scrive nel registro attività chi ha fatto cosa, con lo stato prima e dopo. <see cref="Aggiungi"/> mette la voce nel
/// contesto, così finisce nello stesso SaveChanges della modifica (o entrambe o nessuna); <see cref="RegistraAsync"/>
/// la salva subito, per le azioni che non passano da AppDbContext (Identity salva da sé).
/// </summary>
public sealed class RegistroAttivita(AppDbContext db, UtenteCorrente utente, IHttpContextAccessor http, TimeProvider orologio)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All), // lettere accentate leggibili nel database
        WriteIndented = false,
    };

    public void Aggiungi(string azione, string tipoOggetto, string? oggettoId, object? prima = null, object? dopo = null,
        (string? Id, string? Email)? autore = null)
    {
        var (autoreId, autoreEmail) = autore ?? (utente.UserId, utente.IsAutenticato ? utente.Email : null);
        db.Registro.Add(new VoceRegistro(orologio.GetUtcNow().UtcDateTime, autoreId, autoreEmail, azione, tipoOggetto,
            oggettoId, prima is null ? null : JsonSerializer.Serialize(prima, Json), dopo is null ? null : JsonSerializer.Serialize(dopo, Json),
            http.HttpContext?.Connection.RemoteIpAddress?.ToString()));
    }

    public async Task RegistraAsync(string azione, string tipoOggetto, string? oggettoId, object? prima = null, object? dopo = null,
        (string? Id, string? Email)? autore = null)
    {
        Aggiungi(azione, tipoOggetto, oggettoId, prima, dopo, autore);
        await db.SaveChangesAsync();
    }

    /// <summary>Etichetta leggibile delle azioni note; le altre (anche quelle importate dal vecchio portale) restano col codice.</summary>
    public static string Etichetta(string azione) => azione switch
    {
        "accesso.effettuato" => "Accesso",
        "password.cambiata" => "Password cambiata",
        "password.impostata" => "Password scelta dal link",
        "email.cambio_richiesto" => "Cambio email richiesto",
        "email.cambiata" => "Email di accesso cambiata",
        "utente.invitato" => "Utente invitato",
        "utente.modificato" => "Utente modificato",
        "utente.disattivato" => "Utente disattivato",
        "utente.riattivato" => "Utente riattivato",
        "utente.link_inviato" => "Link di accesso inviato",
        "utente.eliminato" => "Utente eliminato",
        _ => azione,
    };
}
