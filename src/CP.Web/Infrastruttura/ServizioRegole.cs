using CP.Domain.Common;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Regole economiche: nome unico, una sola predefinita, disattivazione senza perdere lo storico. Modificarla o disattivarla
/// ricalcola le commissioni in attesa dei collaboratori i cui contratti la usano (disattivata: si annullano, decisione B1).
/// </summary>
public sealed class ServizioRegole(AppDbContext db, RegistroAttivita registro, TimeProvider orologio, ServizioVendite vendite)
{
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    public async Task<RegolaEconomica> CreaAsync(DatiRegola dati)
    {
        var regola = new RegolaEconomica(dati, Adesso);
        await NomeUnicoAsync(regola);
        await db.InTransazioneAsync(async () =>
        {
            await TogliAltrePredefiniteAsync(regola);
            db.RegoleEconomiche.Add(regola);
            registro.Aggiungi("regola.creata", "regola_economica", regola.Id.ToString(), dopo: Fotografia(regola));
            await db.SaveChangesAsync();
        });
        return regola;
    }

    public async Task AggiornaAsync(RegolaEconomica regola, DatiRegola dati)
    {
        var prima = Fotografia(regola);
        regola.Aggiorna(dati, Adesso);
        await NomeUnicoAsync(regola);
        await db.InTransazioneAsync(async () =>
        {
            await TogliAltrePredefiniteAsync(regola);
            registro.Aggiungi("regola.modificata", "regola_economica", regola.Id.ToString(), prima, Fotografia(regola));
            await db.SaveChangesAsync();
        });
        await RicalcolaAsync(regola);
    }

    public async Task DisattivaAsync(RegolaEconomica regola)
    {
        var prima = Fotografia(regola);
        regola.Disattiva(Adesso);
        registro.Aggiungi("regola.disattivata", "regola_economica", regola.Id.ToString(), prima, Fotografia(regola));
        await db.SaveChangesAsync();
        await RicalcolaAsync(regola);
    }

    private async Task RicalcolaAsync(RegolaEconomica regola) =>
        await vendite.RicalcolaCollaboratoriAsync(await db.Contratti.AsNoTracking().Where(c => c.RegolaEconomicaId == regola.Id)
            .Select(c => c.CollaboratoreId).Distinct().ToListAsync());

    /// <summary>Quanti contratti usano ogni regola.</summary>
    public Task<Dictionary<Guid, int>> ContrattiPerRegolaAsync() =>
        db.Contratti.AsNoTracking().Where(c => c.RegolaEconomicaId != null)
            .GroupBy(c => c.RegolaEconomicaId!.Value).Select(g => new { g.Key, N = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.N);

    private async Task NomeUnicoAsync(RegolaEconomica regola)
    {
        var nomi = await db.RegoleEconomiche.AsNoTracking().Where(r => r.Id != regola.Id).Select(r => r.Nome).ToListAsync();
        if (nomi.Any(n => RegolaEconomica.StessoNome(n, regola.Nome)))
            throw new DomainException("Esiste già una regola economica con questo nome.");
    }

    private async Task TogliAltrePredefiniteAsync(RegolaEconomica regola)
    {
        if (!regola.Predefinita) return;
        foreach (var altra in await db.RegoleEconomiche.Where(r => r.Id != regola.Id && r.Predefinita).ToListAsync())
            altra.TogliPredefinita(Adesso);
    }

    public static object Fotografia(RegolaEconomica r) => new
    {
        nome = r.Nome, tipo = r.Tipo.ToString(), importo = r.Importo, percentuale = r.Percentuale, valuta = r.Valuta,
        valeAncheRinnovi = r.ValeAncheRinnovi, valoreRinnovo = r.ValoreRinnovo, predefinita = r.Predefinita, attiva = r.Attiva,
        righe = r.Righe.Select(x => new
        {
            prodottoId = x.ProdottoId, varianteId = x.VarianteId, prodotto = x.Etichetta, modo = x.Modo.ToString(),
            fatturazione = x.Fatturazione.ToString(), varianti = x.VariantiFatturazione, importi = x.Importi,
        }).ToArray(),
    };
}
