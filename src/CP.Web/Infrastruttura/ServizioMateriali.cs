using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Materiali;
using CP.Infrastructure.Archivio;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>File caricato dal form di un materiale.</summary>
public sealed record FileCaricato(string Nome, byte[] Contenuto);

/// <summary>
/// Materiali per i collaboratori: file nell'archivio (formati controllati anche dai primi byte) oppure link HTTPS,
/// visibilità per tipo di collaboratore o per collaboratori scelti.
/// </summary>
public sealed class ServizioMateriali(AppDbContext db, IArchivioDocumenti archivio, RegistroAttivita registro, TimeProvider orologio,
    ILogger<ServizioMateriali> logger)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    public async Task<Materiale> CreaAsync(DatiMateriale dati, FileCaricato? file, string? link)
    {
        await DestinatariEsistentiAsync(dati);
        var risorsa = file is null ? null : await SalvaFileAsync(file);
        try
        {
            var m = new Materiale(dati, risorsa, risorsa is null ? link : null, Adesso);
            db.Materiali.Add(m);
            registro.Aggiungi("materiale.creato", "materiale", m.Id.ToString(), dopo: Fotografia(m));
            await db.SaveChangesAsync();
            return m;
        }
        catch
        {
            if (risorsa is not null) await archivio.EliminaAsync(risorsa.Chiave);
            throw;
        }
    }

    /// <summary>Senza un file nuovo né un link, il materiale tiene il file che aveva.</summary>
    public async Task AggiornaAsync(Materiale m, DatiMateriale dati, FileCaricato? file, string? link)
    {
        await DestinatariEsistentiAsync(dati);
        var prima = Fotografia(m);
        var vecchio = m.File;
        var nuovo = file is null ? null : await SalvaFileAsync(file);
        try
        {
            m.Aggiorna(dati, Adesso);
            if (nuovo is not null) m.ImpostaRisorsa(nuovo, null, Adesso);
            else if (!string.IsNullOrWhiteSpace(link)) m.ImpostaRisorsa(null, link, Adesso);
            else if (m.File is null && m.LinkEsterno is null) throw new DomainException("Carica il file del materiale oppure indica un link.");
            registro.Aggiungi("materiale.modificato", "materiale", m.Id.ToString(), prima, Fotografia(m));
            await db.SaveChangesAsync();
        }
        catch
        {
            if (nuovo is not null) await archivio.EliminaAsync(nuovo.Chiave);
            throw;
        }
        if (vecchio is not null && vecchio.Chiave != m.File?.Chiave) await EliminaFileAsync(vecchio.Chiave);
    }

    /// <summary>Eliminazione logica; il file viene tolto dall'archivio.</summary>
    public async Task EliminaAsync(Materiale m)
    {
        m.Elimina(Adesso);
        registro.Aggiungi("materiale.eliminato", "materiale", m.Id.ToString(), Fotografia(m), new { eliminato = true });
        await db.SaveChangesAsync();
        if (m.File is { } f) await EliminaFileAsync(f.Chiave);
    }

    /// <summary>Il collaboratore può scaricarlo: materiale visibile a lui e sezione Materiali abilitata (anomalia A9).</summary>
    public static bool PuoScaricare(Materiale m, Collaboratore c) =>
        c.Attivo && c.Vede(SezionePortale.Materiali) && m.VisibileA(c.Id, c.Tipo);

    private async Task DestinatariEsistentiAsync(DatiMateriale dati)
    {
        if (dati.Visibilita != VisibilitaMateriale.Selezionati) return;
        var ids = dati.Destinatari.Distinct().ToList();
        if (await db.Collaboratori.CountAsync(c => ids.Contains(c.Id)) != ids.Count)
            throw new DomainException("Uno dei collaboratori scelti non esiste.");
    }

    private async Task<FileMateriale> SalvaFileAsync(FileCaricato file)
    {
        var estensione = FormatiMateriale.Estensione(file.Nome)
            ?? throw new DomainException("Formato non supportato. Usa PDF, Office, ZIP, PNG, JPG o WEBP.");
        if (file.Contenuto.LongLength > FormatiMateriale.DimensioneMassima) throw new DomainException("Il file non può superare 25 MB.");
        if (!FormatiMateriale.ContenutoValido(estensione, file.Contenuto))
            throw new DomainException("Il contenuto del file non corrisponde al formato dichiarato.");
        var chiave = ChiaviArchivio.Nuova("materiali", estensione);
        await using var flusso = new MemoryStream(file.Contenuto);
        await archivio.SalvaAsync(chiave, flusso);
        var nome = Path.GetFileName(file.Nome);
        return new FileMateriale(chiave, nome.Length > 255 ? nome[..255] : nome, FormatiMateriale.TipoMime(estensione), file.Contenuto.LongLength);
    }

    private async Task EliminaFileAsync(string chiave)
    {
        try { await archivio.EliminaAsync(chiave); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(ex, "File del materiale {Chiave} non eliminato dall'archivio", chiave);
        }
    }

    private static object Fotografia(Materiale m) => new
    {
        titolo = m.Titolo, categoria = m.Categoria, versione = m.Versione, visibilita = m.Visibilita.ToString(),
        destinatari = m.Destinatari, attivo = m.Attivo, risorsa = m.File is not null ? "file" : "link",
        file = m.File?.NomeOriginale, link = m.LinkEsterno,
    };
}
