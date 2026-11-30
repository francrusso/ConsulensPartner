using CP.Domain.Collaboratori;
using CP.Domain.Accessi;
using CP.Infrastructure.Archivio;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace CP.Web.Controllers;

/// <summary>
/// Download dei documenti privati dell'archivio. Lo staff con il permesso della sezione; il partner solo i propri, e solo
/// se la sezione è abilitata nel suo portale (anomalia A9: i permessi si controllano sul server, non solo nell'interfaccia).
/// </summary>
public sealed class DocumentiController(AppDbContext db, IArchivioDocumenti archivio, UtenteCorrente utente) : AppController
{
    /// <summary>Contratto firmato: il PDF, oppure il .p7m firmato digitalmente così com'è.</summary>
    public async Task<IActionResult> Contratto(Guid id)
    {
        if (await db.Contratti.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { FileFirmato: { } chiave } contratto) return NotFound();
        if (!utente.Ha(PermessoStaff.Contratti))
        {
            if (!utente.IsPartner || utente.CollaboratoreId != contratto.CollaboratoreId || !await SezioneAbilitataAsync(SezionePortale.Contratti))
                return Forbid();
        }
        var nome = string.Concat(contratto.Numero.Select(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-'));
        return DocumentiFirmati.FirmatoDigitalmente(chiave)
            ? await DaArchivio(chiave, DocumentiFirmati.TipoP7m, $"{nome}-firmato.pdf.p7m")
            : await DaArchivio(chiave, "application/pdf", $"{nome}-firmato.pdf");
    }

    /// <summary>File di un materiale (i materiali con link esterno si aprono direttamente dal link).</summary>
    public async Task<IActionResult> Materiale(Guid id)
    {
        if (await db.Materiali.AsNoTracking().FirstOrDefaultAsync(m => m.Id == id) is not { } m || m.EliminatoIl is not null || m.File is null)
            return NotFound();
        if (!utente.Ha(PermessoStaff.Materiali))
        {
            if (!m.Attivo || !utente.IsPartner || utente.CollaboratoreId is not { } cid
                || await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid) is not { } c
                || !ServizioMateriali.PuoScaricare(m, c))
                return Forbid();
        }
        return await DaArchivio(m.File.Chiave, m.File.TipoMime, m.File.NomeOriginale);
    }

    private async Task<bool> SezioneAbilitataAsync(SezionePortale sezione) =>
        utente.CollaboratoreId is { } cid
        && await db.Collaboratori.AsNoTracking().FirstOrDefaultAsync(c => c.Id == cid) is { Attivo: true } c && c.Vede(sezione);

    private async Task<IActionResult> DaArchivio(string chiave, string tipo, string nome)
    {
        var flusso = await archivio.ApriAsync(chiave);
        if (flusso is null) return NotFound();
        Response.Headers[HeaderNames.CacheControl] = "private, no-store";
        return File(flusso, tipo, nome); // Content-Disposition attachment con il nome codificato (RFC 6266)
    }
}
