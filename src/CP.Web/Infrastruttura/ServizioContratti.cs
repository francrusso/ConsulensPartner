using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Materiali;
using CP.Infrastructure.Archivio;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>PDF firmato caricato dal form: nome e contenuto.</summary>
public sealed record PdfCaricato(string Nome, byte[] Contenuto);

/// <summary>
/// Contratti dei collaboratori: regole di attivazione, PDF firmato nell'archivio, rinnovo tacito. Ogni modifica (anche un
/// rinnovo tacito o l'eliminazione) ricalcola le commissioni in attesa del collaboratore e quelle di rete che riceve.
/// </summary>
public sealed class ServizioContratti(AppDbContext db, IArchivioDocumenti archivio, RegistroAttivita registro, TimeProvider orologio,
    ServizioVendite vendite, ILogger<ServizioContratti> logger)
{
    public const long DimensioneMassimaPdf = 20 * 1024 * 1024;
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    public async Task<Contratto> CreaAsync(Guid collaboratoreId, DatiContratto dati, PdfCaricato? pdf)
    {
        var contratto = new Contratto(collaboratoreId, dati, Adesso);
        await ControllaAsync(contratto);
        var chiave = pdf is null ? null : await SalvaPdfAsync(pdf);
        try
        {
            contratto.ImpostaFileFirmato(chiave, Adesso);
            db.Contratti.Add(contratto);
            registro.Aggiungi("contratto.creato", "contratto", contratto.Id.ToString(), dopo: Fotografia(contratto));
            await db.SaveChangesAsync();
        }
        catch
        {
            if (chiave is not null) await archivio.EliminaAsync(chiave);
            throw;
        }
        await RinnovaScadutiAsync(contratto.Id, ricalcola: false);
        await vendite.RicalcolaCollaboratoriAsync([contratto.CollaboratoreId]);
        return contratto;
    }

    /// <summary>Aggiorna il contratto; un PDF nuovo sostituisce il vecchio, che viene tolto dall'archivio dopo il salvataggio.</summary>
    public async Task AggiornaAsync(Contratto contratto, DatiContratto dati, PdfCaricato? pdf, bool rimuoviPdf)
    {
        var prima = Fotografia(contratto);
        var vecchioFile = contratto.FileFirmato;
        contratto.Aggiorna(dati, Adesso);
        await ControllaAsync(contratto);
        var chiave = pdf is null ? null : await SalvaPdfAsync(pdf);
        try
        {
            if (chiave is not null) contratto.ImpostaFileFirmato(chiave, Adesso);
            else if (rimuoviPdf) contratto.ImpostaFileFirmato(null, Adesso);
            registro.Aggiungi("contratto.modificato", "contratto", contratto.Id.ToString(), prima, Fotografia(contratto));
            await db.SaveChangesAsync();
        }
        catch
        {
            if (chiave is not null) await archivio.EliminaAsync(chiave);
            throw;
        }
        if (vecchioFile is not null && vecchioFile != contratto.FileFirmato) await EliminaFileAsync(vecchioFile);
        await RinnovaScadutiAsync(contratto.Id, ricalcola: false);
        await vendite.RicalcolaCollaboratoriAsync([contratto.CollaboratoreId]);
    }

    /// <summary>
    /// Eliminazione definitiva, come nel vecchio portale (decisione B1): lo storico resta nel registro attività e le
    /// commissioni in attesa del suo periodo si annullano con il ricalcolo.
    /// </summary>
    public async Task EliminaAsync(Contratto contratto)
    {
        registro.Aggiungi("contratto.eliminato", "contratto", contratto.Id.ToString(), Fotografia(contratto));
        db.Contratti.Remove(contratto);
        await db.SaveChangesAsync();
        if (contratto.FileFirmato is { } f) await EliminaFileAsync(f);
        await vendite.RicalcolaCollaboratoriAsync([contratto.CollaboratoreId]);
    }

    /// <summary>
    /// Rinnovo tacito dei contratti scaduti (tutti, o solo quello indicato). Lo lancia il servizio in background ogni ora
    /// e il salvataggio di un contratto. Restituisce quanti contratti sono stati rinnovati.
    /// </summary>
    public async Task<int> RinnovaScadutiAsync(Guid? soloContratto = null, bool ricalcola = true)
    {
        var adesso = Adesso;
        var candidati = await db.Contratti
            .Where(c => c.RinnovoTacito && c.ScadenzaIl != null && c.ScadenzaIl <= adesso
                        && (c.Stato == StatoContratto.FirmatoAttivo || c.Stato == StatoContratto.Scaduto)
                        && (soloContratto == null || c.Id == soloContratto))
            .ToListAsync();
        var rinnovati = 0;
        var collaboratori = new List<Guid>();
        foreach (var c in candidati)
        {
            var prima = new { stato = c.Stato.ToString(), scadenza = c.ScadenzaIl };
            var altri = await db.Contratti.Where(x => x.CollaboratoreId == c.CollaboratoreId && x.Id != c.Id).ToListAsync();
            var n = c.RinnovaTacitamente(adesso, altri);
            if (n == 0) continue;
            registro.Aggiungi("contratto.rinnovato_automaticamente", "contratto", c.Id.ToString(), prima,
                new { stato = c.Stato.ToString(), scadenza = c.ScadenzaIl, rinnovi = n }, autore: (null, null));
            rinnovati++;
            collaboratori.Add(c.CollaboratoreId);
        }
        if (rinnovati > 0) await db.SaveChangesAsync();
        // Il periodo rinnovato copre altre vendite: le commissioni si ricalcolano.
        if (ricalcola && rinnovati > 0) await vendite.RicalcolaCollaboratoriAsync(collaboratori);
        return rinnovati;
    }

    /// <summary>Regole che dipendono da altri dati: numero unico, collaboratore attivo, regola attiva, nessuna sovrapposizione.</summary>
    private async Task ControllaAsync(Contratto c)
    {
        if (await db.Contratti.AnyAsync(x => x.Id != c.Id && x.Numero == c.Numero))
            throw new DomainException("Esiste già un contratto con questo numero.");
        var collaboratore = await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(x => x.Id == c.CollaboratoreId)
            ?? throw new DomainException("Collaboratore non trovato.");
        bool? regolaAttiva = c.RegolaEconomicaId is { } r
            ? await db.RegoleEconomiche.AsNoTracking().Where(x => x.Id == r).Select(x => (bool?)x.Attiva).FirstOrDefaultAsync() ?? false
            : null;
        var altri = await db.Contratti.AsNoTracking().Where(x => x.CollaboratoreId == c.CollaboratoreId && x.Id != c.Id).ToListAsync();
        c.ControllaAttivazione(collaboratore.Attivo, regolaAttiva, altri);
    }

    /// <summary>Un PDF, oppure un PDF firmato digitalmente (.p7m, CAdES) che si conserva così com'è.</summary>
    private async Task<string> SalvaPdfAsync(PdfCaricato pdf)
    {
        var estensione = Path.GetExtension(pdf.Nome).ToLowerInvariant();
        if (estensione is not (".pdf" or DocumentiFirmati.EstensioneP7m))
            throw new DomainException("Il contratto firmato deve essere un PDF o un PDF firmato digitalmente (.p7m).");
        if (pdf.Contenuto.LongLength > DimensioneMassimaPdf) throw new DomainException("Il contratto firmato non può superare 20 MB.");
        if (estensione == ".pdf" && !FormatiMateriale.FirmaPdf(pdf.Contenuto)) throw new DomainException("Il file caricato non è un PDF valido.");
        if (estensione == DocumentiFirmati.EstensioneP7m && DocumentiFirmati.PdfDaP7m(pdf.Contenuto) is null)
            throw new DomainException("Il file .p7m non è un PDF firmato digitalmente valido.");
        var chiave = ChiaviArchivio.Nuova("contratti", estensione);
        await using var flusso = new MemoryStream(pdf.Contenuto);
        await archivio.SalvaAsync(chiave, flusso);
        return chiave;
    }

    private async Task EliminaFileAsync(string chiave)
    {
        try { await archivio.EliminaAsync(chiave); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            logger.LogWarning(ex, "PDF del contratto {Chiave} non eliminato dall'archivio", chiave);
        }
    }

    private static object Fotografia(Contratto c) => new
    {
        numero = c.Numero, tipo = c.Tipo, stato = c.Stato.ToString(), collaboratoreId = c.CollaboratoreId,
        regolaEconomicaId = c.RegolaEconomicaId, decorrenza = c.DecorrenzaIl, scadenza = c.ScadenzaIl, ricorrente = c.Ricorrente,
        rinnovoTacito = c.RinnovoTacito, mesiRinnovo = c.MesiRinnovo, modalitaRinnovo = c.ModalitaRinnovo.ToString(),
        giorniPreavviso = c.GiorniPreavviso, pdfFirmato = c.FileFirmato is not null,
    };
}
