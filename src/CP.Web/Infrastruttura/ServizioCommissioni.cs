using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Vendite;
using CP.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Sezione "PagamentiMensili": il collaboratore le cui commissioni approvate si segnano pagate ogni mese dal giorno 10
/// (<c>MONTHLY_PAID_COLLABORATOR_ID</c> del vecchio portale). Senza <see cref="Attivi"/> il servizio non segna nulla da sé.
/// </summary>
public sealed class OpzioniPagamentiMensili
{
    public bool Attivi { get; set; }
    public Guid? CollaboratoreId { get; set; }
}

public sealed record EsitoPagamentiMensili(string Mese, string Scadenza, int Pagabili, int Segnate, decimal Totale);

/// <summary>Quante commissioni in attesa si annullerebbero, e per quanto (avvisi prima di disattivare o eliminare, decisione B1).</summary>
public sealed record Impatto(int Numero, decimal Totale);

/// <summary>Le azioni dello staff sulle commissioni: approvare, segnare pagate, inserire o correggere a mano, eliminare.</summary>
public sealed class ServizioCommissioni(AppDbContext db, RegistroAttivita registro, TimeProvider orologio, IOptions<OpzioniPagamentiMensili> mensili)
{
    public const int MassimoSelezione = 200;
    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;

    /// <summary>Approva le commissioni in attesa tra quelle scelte (le altre si saltano). Restituisce quante.</summary>
    public async Task<int> ApprovaAsync(IReadOnlyCollection<Guid> ids)
    {
        var scelte = await Scelte(ids).Where(k => k.Stato == StatoCommissione.InAttesa && !k.Sospesa).ToListAsync();
        foreach (var k in scelte) k.Approva(Adesso);
        if (scelte.Count == 0) throw new DomainException("Nessuna delle commissioni scelte è in attesa di approvazione.");
        registro.Aggiungi("commissione.approvata", "commissione", scelte.Count == 1 ? scelte[0].Id.ToString() : null,
            new { stato = "InAttesa", ids = scelte.Select(k => k.Id) }, new { stato = "DaPagare", numero = scelte.Count });
        await db.SaveChangesAsync();
        return scelte.Count;
    }

    /// <summary>Segna pagate le commissioni da pagare tra quelle scelte, con data e riferimento del pagamento.</summary>
    public async Task<int> SegnaPagateAsync(IReadOnlyCollection<Guid> ids, DateOnly data, string riferimento, string? note)
    {
        if (string.IsNullOrWhiteSpace(riferimento)) throw new DomainException("Indica data e riferimento del pagamento.");
        var scelte = await Scelte(ids).Where(k => k.Stato == StatoCommissione.DaPagare && !k.Sospesa).ToListAsync();
        var pagataIl = data.ToDateTime(new TimeOnly(12, 0), DateTimeKind.Utc);
        foreach (var k in scelte) k.SegnaPagata(pagataIl, riferimento, note, Adesso);
        if (scelte.Count == 0) throw new DomainException("Nessuna delle commissioni scelte è pronta per il pagamento.");
        registro.Aggiungi("commissione.pagata", "commissione", scelte.Count == 1 ? scelte[0].Id.ToString() : null,
            new { stato = "DaPagare", ids = scelte.Select(k => k.Id) },
            new { stato = "Pagata", numero = scelte.Count, pagataIl, riferimento = riferimento.Trim(), note });
        await db.SaveChangesAsync();
        return scelte.Count;
    }

    private IQueryable<Commissione> Scelte(IReadOnlyCollection<Guid> ids)
    {
        if (ids.Count == 0 || ids.Count > MassimoSelezione) throw new DomainException($"Scegli da 1 a {MassimoSelezione} commissioni.");
        return db.Commissioni.Where(k => ids.Contains(k.Id) && k.EliminataIl == null);
    }

    /// <summary>
    /// Nuova commissione a mano o modifica di una esistente: da qui è manuale e i ricalcoli non la toccano. Una per vendita e
    /// beneficiario: se ce n'era una eliminata, torna quella.
    /// </summary>
    public async Task<Commissione> SalvaAsync(Commissione? commissione, DatiCommissioneManuale d)
    {
        if (!await db.Collaboratori.AnyAsync(c => c.Id == d.BeneficiarioId)) throw new DomainException("Collaboratore beneficiario non trovato.");
        if (d.VenditaId is { } v && !await db.Vendite.AnyAsync(x => x.Id == v)) throw new DomainException("Vendita associata non trovata.");
        if (d.RegolaEconomicaId is { } r && !await db.RegoleEconomiche.AnyAsync(x => x.Id == r)) throw new DomainException("Regola economica non trovata.");
        if (commissione is null && d.VenditaId is { } venditaId)
        {
            var stessa = await db.Commissioni.FirstOrDefaultAsync(k => k.VenditaId == venditaId && k.BeneficiarioId == d.BeneficiarioId);
            if (stessa is { EliminataIl: not null }) commissione = stessa;
            else if (stessa is not null) throw new DomainException("Esiste già una commissione per questa vendita e questo beneficiario.");
        }
        var prima = commissione is null ? null : Fotografia(commissione);
        if (commissione is null) db.Commissioni.Add(commissione = Commissione.Nuova(d, Adesso));
        else commissione.ModificaManuale(d, Adesso);
        registro.Aggiungi(prima is null ? "commissione.creata" : "commissione.modificata", "commissione", commissione.Id.ToString(), prima, Fotografia(commissione));
        await db.SaveChangesAsync();
        return commissione;
    }

    public async Task EliminaAsync(Commissione commissione)
    {
        var prima = Fotografia(commissione);
        commissione.Elimina(Adesso);
        registro.Aggiungi("commissione.eliminata", "commissione", commissione.Id.ToString(), prima, Fotografia(commissione));
        await db.SaveChangesAsync();
    }

    /// <summary>Commissioni automatiche in attesa che usano la regola: si annullano se la si disattiva (B1).</summary>
    public async Task<Impatto> InAttesaPerRegolaAsync(Guid regolaId)
    {
        var importi = await db.Commissioni.AsNoTracking()
            .Where(k => k.RegolaEconomicaId == regolaId && k.Stato == StatoCommissione.InAttesa && !k.Manuale && k.EliminataIl == null)
            .Select(k => k.Importo).ToListAsync();
        return new Impatto(importi.Count, importi.Sum());
    }

    /// <summary>Commissioni automatiche in attesa del collaboratore per vendite del periodo del contratto: si annullano se lo si elimina (B1).</summary>
    public async Task<Impatto> InAttesaPerContrattoAsync(Contratto contratto)
    {
        var righe = await db.Commissioni.AsNoTracking()
            .Where(k => k.BeneficiarioId == contratto.CollaboratoreId && k.Stato == StatoCommissione.InAttesa && !k.Manuale && k.EliminataIl == null && k.VenditaId != null)
            .Join(db.Vendite.AsNoTracking(), k => k.VenditaId, v => v.Id, (k, v) => new { k.Importo, Vendita = v })
            .ToListAsync();
        var nel = righe.Where(x => contratto.ValeAl(x.Vendita.DataCompetenza)).ToList();
        return new Impatto(nel.Count, nel.Sum(x => x.Importo));
    }

    /// <summary>
    /// Pagamenti mensili (<c>settleMonthlyCommissions</c>): le commissioni da pagare del collaboratore configurato, con
    /// competenza nei mesi già scaduti al giorno 10, diventano pagate con il riferimento <c>AUTO-MENSILE-aaaa-mm-10</c>. Non
    /// sposta denaro. Le sospese restano fuori (A2). Senza <paramref name="applica"/> conta soltanto.
    /// </summary>
    public async Task<EsitoPagamentiMensili> PagamentiMensiliAsync(bool applica)
    {
        if (mensili.Value.CollaboratoreId is not { } beneficiario) throw new DomainException("Pagamenti mensili non configurati: manca il collaboratore.");
        if (!await db.Collaboratori.AnyAsync(c => c.Id == beneficiario)) throw new DomainException("Il collaboratore dei pagamenti mensili non esiste.");
        var adesso = Adesso;
        var (mese, scadenza) = PagamentiMensili.Finestra(adesso);
        var righe = await db.Commissioni
            .Where(k => k.BeneficiarioId == beneficiario && k.Stato == StatoCommissione.DaPagare && !k.Sospesa && k.EliminataIl == null)
            .GroupJoin(db.Vendite, k => k.VenditaId, v => v.Id, (k, v) => new { k, v })
            .SelectMany(x => x.v.DefaultIfEmpty(), (x, v) => new { Commissione = x.k, Vendita = v })
            .ToListAsync();
        var pagabili = righe.Where(x => PagamentiMensili.PrimaDelMese(x.Vendita?.DataCompetenza ?? x.Commissione.CreatoIl, mese)).Select(x => x.Commissione).ToList();
        if (!applica || pagabili.Count == 0) return new EsitoPagamentiMensili(mese, scadenza, pagabili.Count, 0, pagabili.Sum(k => k.Importo));
        var riferimento = $"AUTO-MENSILE-{scadenza}";
        foreach (var k in pagabili)
            k.SegnaPagata(adesso, riferimento, "Registrazione automatica dello stato al giorno 10. Nessun trasferimento di denaro eseguito.", adesso);
        registro.Aggiungi("commissione.pagamento_mensile", "commissione", null,
            new { stato = "DaPagare", beneficiario, ids = pagabili.Select(k => k.Id) },
            new { stato = "Pagata", numero = pagabili.Count, riferimento, mese, scadenza }, autore: (null, null));
        await db.SaveChangesAsync();
        return new EsitoPagamentiMensili(mese, scadenza, pagabili.Count, pagabili.Count, pagabili.Sum(k => k.Importo));
    }

    private static object Fotografia(Commissione k) => new
    {
        k.VenditaId, k.BeneficiarioId, k.RegolaEconomicaId, k.Importo, k.Valuta, stato = k.Stato.ToString(), tipo = k.Tipo.ToString(),
        k.Sospesa, k.Manuale, k.Motivo, k.PagataIl, k.RiferimentoPagamento, k.NotePagamento, k.EliminataIl,
    };
}

/// <summary>
/// Pagamenti mensili in background: ogni ora controlla se ci sono commissioni da segnare pagate. Parte solo con
/// <c>PagamentiMensili:Attivi</c> = true; prima conviene guardare l'anteprima nella pagina Commissioni.
/// </summary>
public sealed class PagamentiMensiliAutomatici(IServiceScopeFactory scope, IOptions<OpzioniPagamentiMensili> opzioni,
    ILogger<PagamentiMensiliAutomatici> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!opzioni.Value.Attivi || opzioni.Value.CollaboratoreId is null) return;
        using var timer = new PeriodicTimer(TimeSpan.FromHours(1));
        do
        {
            try
            {
                using var s = scope.CreateScope();
                var esito = await s.ServiceProvider.GetRequiredService<ServizioCommissioni>().PagamentiMensiliAsync(applica: true);
                if (esito.Segnate > 0) logger.LogInformation("Pagamenti mensili: {Numero} commissioni segnate pagate ({Scadenza})", esito.Segnate, esito.Scadenza);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Pagamenti mensili non riusciti");
            }
            try { if (!await timer.WaitForNextTickAsync(stop)) return; }
            catch (OperationCanceledException) { return; }
        }
        while (true);
    }
}
