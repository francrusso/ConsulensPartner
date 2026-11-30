using System.Globalization;
using System.Text;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Controllers;

public sealed record RigaCampagna(Campagna Campagna, string Partner, int Lotti, int Codici, int Usati);

public sealed class CampagneViewModel
{
    public required List<RigaCampagna> Righe { get; init; }
    public bool Eliminate { get; init; }
}

public sealed class CampagnaForm
{
    public Guid? PartnerId { get; set; }
    public string Nome { get; set; } = "Revolut Pro — prova 6 / 3 mesi";
    public int Forfettario { get; set; } = ConfigurazioneCampagna.Predefinita.ProdottiProva.Forfettario;
    public int Semplificato { get; set; } = ConfigurazioneCampagna.Predefinita.ProdottiProva.Semplificato;
    public int Ordinario { get; set; } = ConfigurazioneCampagna.Predefinita.ProdottiProva.Ordinario;
    public int Apertura { get; set; } = ConfigurazioneCampagna.Predefinita.ProdottoApertura;
    public string Annuali { get; set; } = string.Join(", ", ConfigurazioneCampagna.Predefinita.ProdottiAnnuali);

    public ConfigurazioneCampagna Configurazione() => ConfigurazioneCampagna.Crea(Forfettario, Semplificato, Ordinario, Apertura,
        Annuali.Split([',', ';', ' ', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(x => int.TryParse(x, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new DomainException($"'{x}' non è un id di prodotto valido.")).ToList());

    public static CampagnaForm Da(Campagna c) => new()
    {
        PartnerId = c.PartnerId, Nome = c.Nome, Forfettario = c.Configurazione.ProdottiProva.Forfettario, Semplificato = c.Configurazione.ProdottiProva.Semplificato,
        Ordinario = c.Configurazione.ProdottiProva.Ordinario, Apertura = c.Configurazione.ProdottoApertura, Annuali = string.Join(", ", c.Configurazione.ProdottiAnnuali),
    };
}

public sealed class SchedaCampagnaForm
{
    public Campagna? Campagna { get; init; }
    public required CampagnaForm Form { get; init; }
    public required List<(Guid Id, string Nome)> Partner { get; init; }
}

public sealed record RigaLotto(LottoCodici Lotto, int Usati);

public sealed class DettaglioCampagnaViewModel
{
    public required Campagna Campagna { get; init; }
    public required string Partner { get; init; }
    public required List<RigaLotto> Lotti { get; init; }
    public required List<ProgressoConsegna> Consegne { get; init; }
    public OperazioneCampagna? InSospeso { get; init; }
    public bool Eliminati { get; init; }
    public bool WooCommerce { get; init; }
}

public sealed record RigaCodice(CodiceCampagna Codice, LottoCodici Lotto, string? Testo);

public sealed class CodiciViewModel
{
    public required Campagna Campagna { get; init; }
    public required List<RigaCodice> Righe { get; init; }
    public required List<LottoCodici> Lotti { get; init; }
    public Guid? LottoId { get; init; }
    public PianoRevolut? Piano { get; init; }
    public string Uso { get; init; } = "tutti";
    public bool Eliminati { get; init; }
    public bool InSospeso { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
    public int Totale { get; init; }
}

public sealed class ModificaElementoViewModel
{
    public required AmbitoCampagna Ambito { get; init; }
    public required ElementoCampagna Elemento { get; init; }
    public required Guid CampagnaId { get; init; }
    public LottoCodici? Lotto { get; init; }
    public CampagnaForm? FormCampagna { get; init; }
    public List<(Guid Id, string Nome)> Partner { get; init; } = [];
}

public sealed class CreditiViewModel
{
    public required List<RigaCredito> Righe { get; init; }
    public required TotaliCrediti Totali { get; init; }
    public required List<(Guid Id, string Nome)> Campagne { get; init; }
    public Guid? CampagnaId { get; init; }
    public FiltroCredito Filtro { get; init; }
    public string? Ricerca { get; init; }
    public int Pagina { get; init; }
    public int Pagine { get; init; }
}

/// <summary>
/// Campagne partner Revolut: campagne, lotti e consegne di codici, prove e acquisti, crediti dell'apertura P.IVA. Ogni
/// cambiamento passa da WooCommerce (plugin Consulens Partner Campaigns) prima di valere. Permesso "Coupon e campagne".
/// </summary>
[Authorize(Policy = Policy.Coupon)]
public sealed class CampagneController(AppDbContext db, ServizioCampagne servizio, IClienteWooCommerce woo, TimeProvider orologio) : AppController
{
    public const int PerPagina = 100;

    public async Task<IActionResult> Index(bool eliminate = false)
    {
        var campagne = await db.Campagne.AsNoTracking().Where(c => eliminate || c.EliminatoIl == null).OrderByDescending(c => c.CreatoIl).ToListAsync();
        var nomi = await db.Collaboratori.AsNoTracking().ToDictionaryAsync(c => c.Id, c => c.Nome);
        var lotti = await db.LottiCodici.AsNoTracking().Select(l => new { l.Id, l.CampagnaId }).ToListAsync();
        var codici = await db.CodiciCampagna.AsNoTracking().GroupBy(c => c.LottoId)
            .Select(g => new { g.Key, Totale = g.Count(), Usati = g.Count(c => c.Utilizzo.OrdineProvaId > 0) }).ToListAsync();
        return View(new CampagneViewModel
        {
            Eliminate = eliminate,
            Righe = campagne.Select(c =>
            {
                var suoi = lotti.Where(l => l.CampagnaId == c.Id).Select(l => l.Id).ToHashSet();
                var conteggi = codici.Where(x => suoi.Contains(x.Key)).ToList();
                return new RigaCampagna(c, nomi.GetValueOrDefault(c.PartnerId, "?"), suoi.Count, conteggi.Sum(x => x.Totale), conteggi.Sum(x => x.Usati));
            }).ToList(),
        });
    }

    [HttpGet]
    public async Task<IActionResult> Nuova() => View("SchedaCampagna", await SchedaCampagna(null, new CampagnaForm()));

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Nuova(CampagnaForm form)
    {
        try
        {
            if (form.PartnerId is not { } partner) throw new DomainException("Seleziona un partner attivo.");
            var c = await servizio.CreaCampagnaAsync(partner, form.Nome, form.Configurazione());
            Conferma($"Campagna {c.Nome} creata.");
            return RedirectToAction(nameof(Dettaglio), new { id = c.Id });
        }
        catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        return View("SchedaCampagna", await SchedaCampagna(null, form));
    }

    public async Task<IActionResult> Dettaglio(Guid id, bool eliminati = false)
    {
        if (await db.Campagne.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.CampagnaId == id && (eliminati || l.EliminatoIl == null))
            .OrderByDescending(l => l.CreatoIl).ToListAsync();
        var idLotti = lotti.Select(l => l.Id).ToList();
        var usati = await db.CodiciCampagna.AsNoTracking().Where(k => idLotti.Contains(k.LottoId) && k.Utilizzo.OrdineProvaId > 0)
            .GroupBy(k => k.LottoId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N);
        var consegne = new List<ProgressoConsegna>();
        foreach (var k in await db.ConsegneCodici.AsNoTracking().Where(x => x.CampagnaId == id).OrderByDescending(x => x.CreatoIl).Select(x => x.Id).ToListAsync())
            consegne.Add(await servizio.ProgressoAsync(k));
        return View(new DettaglioCampagnaViewModel
        {
            Campagna = c, Partner = await db.Collaboratori.AsNoTracking().Where(x => x.Id == c.PartnerId).Select(x => x.Nome).FirstOrDefaultAsync() ?? "?",
            Lotti = lotti.Select(l => new RigaLotto(l, usati.GetValueOrDefault(l.Id))).ToList(), Consegne = consegne, Eliminati = eliminati,
            InSospeso = await db.OperazioniCampagna.AsNoTracking().FirstOrDefaultAsync(o => o.CampagnaId == id && o.Stato == StatoOperazione.InAttesa),
            WooCommerce = woo.Configurato,
        });
    }

    public async Task<IActionResult> Codici(Guid id, Guid? lottoId, PianoRevolut? piano, string uso = "tutti", bool eliminati = false, int pagina = 1)
    {
        if (await db.Campagne.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) is not { } c) return NotFound();
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.CampagnaId == id).OrderByDescending(l => l.CreatoIl).ToListAsync();
        var scelti = lotti.Where(l => (lottoId == null || l.Id == lottoId) && (piano == null || l.Piano == piano) && (eliminati || !l.Eliminato)).Select(l => l.Id).ToList();
        var query = db.CodiciCampagna.AsNoTracking().Where(k => scelti.Contains(k.LottoId) && (eliminati || k.EliminatoIl == null));
        if (uso == "usati") query = query.Where(k => k.Utilizzo.OrdineProvaId > 0);
        else if (uso == "liberi") query = query.Where(k => k.Utilizzo.OrdineProvaId == 0);
        var totale = await query.CountAsync();
        var pagine = Math.Max(1, (int)Math.Ceiling(totale / (double)PerPagina));
        pagina = Math.Clamp(pagina, 1, pagine);
        var codici = await query.OrderByDescending(k => k.CreatoIl).ThenBy(k => k.Id).Skip((pagina - 1) * PerPagina).Take(PerPagina).ToListAsync();
        return View(new CodiciViewModel
        {
            Campagna = c, Lotti = lotti, LottoId = lottoId, Piano = piano, Uso = uso, Eliminati = eliminati, Pagina = pagina, Pagine = pagine, Totale = totale,
            Righe = codici.Select(k => new RigaCodice(k, lotti.First(l => l.Id == k.LottoId), servizio.Testo(k))).ToList(),
            InSospeso = await db.OperazioniCampagna.AnyAsync(o => o.CampagnaId == id && o.Stato == StatoOperazione.InAttesa),
        });
    }

    // ---------------------------------------------------------------- Modifiche (coda delle operazioni)

    [HttpGet]
    public async Task<IActionResult> Modifica(AmbitoCampagna ambito, Guid id) =>
        await ModelloModifica(ambito, id) is { } m ? View(m) : NotFound();

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Modifica(AmbitoCampagna ambito, Guid id, CampagnaForm campagna, string? nome, string? nota, FasciaBeneficio? fascia,
        DateTime? scadeIl, bool cambiaScadenza = false)
    {
        if (await ModelloModifica(ambito, id) is not { } m) return NotFound();
        try
        {
            var dati = ambito switch
            {
                AmbitoCampagna.Campagna => new DatiModifica(Nome: campagna.Nome, Configurazione: campagna.Configurazione()),
                AmbitoCampagna.Lotto => new DatiModifica(Nome: nome, Fascia: fascia, CambiaScadenza: true, ScadeIl: Utc(scadeIl)),
                _ => new DatiModifica(Nota: nota, Fascia: fascia, CambiaScadenza: cambiaScadenza, ScadeIl: Utc(scadeIl)),
            };
            await servizio.GestisciAsync(ambito, id, AzioneCampagna.Modifica, dati);
            Conferma("Modifica confermata da WooCommerce.");
            return RedirectToAction(nameof(Dettaglio), new { id = m.CampagnaId });
        }
        catch (DomainException ex) { ModelState.AddModelError("", ex.Message); }
        return View(m);
    }

    /// <summary>Attiva, disattiva, elimina o ripristina una campagna, un lotto o un codice.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Stato(AmbitoCampagna ambito, Guid id, AzioneCampagna azione, string? ritorno)
    {
        try
        {
            if (azione == AzioneCampagna.Modifica) throw new DomainException("Modifica non valida.");
            await servizio.GestisciAsync(ambito, id, azione);
            Conferma($"{azione.Nome()}: confermato da WooCommerce.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Riprova(Guid operazioneId, string? ritorno)
    {
        try
        {
            await servizio.RiprovaAsync(operazioneId);
            Conferma("Modifica confermata da WooCommerce.");
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    // ---------------------------------------------------------------- Lotti

    /// <summary>Nuovo lotto di un piano; oltre 500 codici diventa una consegna, elaborata a blocchi.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> NuovoLotto(Guid id, PianoRevolut piano, int quantita, DateOnly? scadeIl)
    {
        try
        {
            var scadenza = scadeIl?.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Utc);
            if (quantita < 1) throw new DomainException("Indica un piano e una quantità intera positiva.");
            if (quantita > CodiciCampagna.MassimoLotto)
            {
                var consegna = await servizio.CreaConsegnaAsync(Guid.NewGuid(), id, $"Revolut {piano.Nome()}",
                    PianiRevolut.Tutti.ToDictionary(p => p, p => p == piano ? quantita : 0), scadenza);
                Conferma($"Consegna di {quantita} codici creata: premi «Genera e sincronizza» per elaborarla a blocchi da 500.");
                return RedirectToAction(nameof(Dettaglio), new { id, consegna = consegna.Id });
            }
            var lotto = await servizio.CreaLottoAsync(id, piano, quantita, scadenza);
            Conferma("Lotto generato. Scarica il CSV dei codici per consegnarli, poi sincronizza il lotto con WooCommerce.");
            return RedirectToAction(nameof(Dettaglio), new { id, nuovo = lotto.Id });
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Dettaglio), new { id });
    }

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> Sincronizza(Guid lottoId) => SuLotto(lottoId, async () =>
    {
        await servizio.SincronizzaLottoAsync(lottoId);
        return "Lotto sincronizzato con WooCommerce.";
    });

    [HttpPost, ValidateAntiForgeryToken]
    public Task<IActionResult> AggiornaUtilizzi(Guid lottoId) => SuLotto(lottoId, async () =>
        $"Utilizzi aggiornati per {await servizio.AggiornaUtilizziAsync(lottoId)} codici.");

    [HttpPost, ValidateAntiForgeryToken, RequestSizeLimit(200_000)]
    public Task<IActionResult> Recupera(Guid lottoId, IFormFile? csv) => SuLotto(lottoId, async () =>
    {
        if (csv is not { Length: > 0 and <= 100_000 }) throw new DomainException("Carica il CSV del singolo lotto (al massimo 100 KB).");
        using var lettore = new StreamReader(csv.OpenReadStream(), Encoding.UTF8);
        return $"Recuperati {await servizio.RecuperaCodiciAsync(lottoId, await lettore.ReadToEndAsync())} codici.";
    });

    /// <summary>I codici del lotto in CSV (testo completo): da consegnare e da conservare.</summary>
    public async Task<IActionResult> ScaricaLotto(Guid lottoId)
    {
        try { return Csv(await servizio.CsvLottoAsync(lottoId), $"revolut-{lottoId}.csv"); }
        catch (DomainException ex)
        {
            Errore(ex.Message);
            var campagna = await db.LottiCodici.AsNoTracking().Where(l => l.Id == lottoId).Select(l => l.CampagnaId).FirstOrDefaultAsync();
            return RedirectToAction(nameof(Dettaglio), new { id = campagna });
        }
    }

    private async Task<IActionResult> SuLotto(Guid lottoId, Func<Task<string>> azione)
    {
        var campagna = await db.LottiCodici.AsNoTracking().Where(l => l.Id == lottoId).Select(l => (Guid?)l.CampagnaId).FirstOrDefaultAsync();
        if (campagna is null) return NotFound();
        try { Conferma(await azione()); }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Dettaglio), new { id = campagna });
    }

    // ---------------------------------------------------------------- Codici

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AttivaProva(Guid codiceId, string? ritorno)
    {
        try { await servizio.AttivaProvaAsync(codiceId); Conferma("Prova attivata."); }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Revoca(Guid codiceId, string? ritorno)
    {
        try { await servizio.RevocaAsync(codiceId); Conferma("Codice revocato."); }
        catch (DomainException ex) { Errore(ex.Message); }
        return Torna(ritorno);
    }

    /// <summary>Acquisti confermati in CSV inglese per Revolut, senza limite di righe.</summary>
    public async Task<IActionResult> EsportaAcquisti(Guid id, Guid? lottoId, PianoRevolut? piano, bool eliminati = false)
    {
        try { return Csv(await servizio.CsvAcquistiAsync(id, lottoId, piano, eliminati), $"revolut-trial-purchases-{orologio.GetUtcNow():yyyy-MM-dd}.csv"); }
        catch (DomainException ex)
        {
            Errore(ex.Message);
            return RedirectToAction(nameof(Codici), new { id, lottoId, piano, eliminati });
        }
    }

    // ---------------------------------------------------------------- Consegne

    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> NuovaConsegna(Guid id, Guid consegnaId, string? nome, int standard, int plus, int premium, int metal, int ultra, DateOnly? scadeIl)
    {
        try
        {
            var ripartizione = new Dictionary<PianoRevolut, int>
            {
                [PianoRevolut.Standard] = standard, [PianoRevolut.Plus] = plus, [PianoRevolut.Premium] = premium,
                [PianoRevolut.Metal] = metal, [PianoRevolut.Ultra] = ultra,
            };
            var c = await servizio.CreaConsegnaAsync(consegnaId, id, nome ?? "", ripartizione, scadeIl?.ToDateTime(new TimeOnly(23, 59, 59), DateTimeKind.Utc));
            Conferma($"Consegna di {c.Totale} codici creata: premi «Genera e sincronizza».");
            return RedirectToAction(nameof(Dettaglio), new { id, consegna = c.Id });
        }
        catch (DomainException ex) { Errore(ex.Message); }
        return RedirectToAction(nameof(Dettaglio), new { id });
    }

    /// <summary>Un passo della consegna (un blocco generato o un lotto sincronizzato), chiamato in ciclo dalla pagina.</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> Avanza(Guid consegnaId)
    {
        try
        {
            var p = await servizio.AvanzaAsync(consegnaId);
            return Json(new { fatta = p.Fatta, generati = p.GeneratiTotale, sincronizzati = p.SincronizzatiTotale, totale = p.Totale });
        }
        catch (DomainException ex) { return BadRequest(new { errore = ex.Message }); }
    }

    public async Task<IActionResult> ScaricaConsegna(Guid consegnaId)
    {
        try { return Csv(await servizio.CsvConsegnaAsync(consegnaId), $"revolut-codes-{consegnaId}.csv"); }
        catch (DomainException ex)
        {
            Errore(ex.Message);
            var campagna = await db.ConsegneCodici.AsNoTracking().Where(c => c.Id == consegnaId).Select(c => c.CampagnaId).FirstOrDefaultAsync();
            return RedirectToAction(nameof(Dettaglio), new { id = campagna });
        }
    }

    // ---------------------------------------------------------------- Crediti

    public async Task<IActionResult> Crediti(Guid? campagnaId, FiltroCredito filtro = FiltroCredito.Residuo, string? q = null, int pagina = 1)
    {
        var (righe, totali, pagine) = await servizio.CreditiAsync(campagnaId, filtro, q, pagina);
        return View(new CreditiViewModel
        {
            Righe = righe, Totali = totali, CampagnaId = campagnaId, Filtro = filtro, Ricerca = q, Pagina = Math.Clamp(pagina, 1, pagine), Pagine = pagine,
            Campagne = (await db.Campagne.AsNoTracking().OrderBy(c => c.Nome).Select(c => new { c.Id, c.Nome }).ToListAsync()).Select(c => (c.Id, c.Nome)).ToList(),
        });
    }

    /// <summary>Aggiorna gli utilizzi di un lotto alla volta (chiamato in ciclo dalla pagina dei crediti).</summary>
    [HttpPost, ValidateAntiForgeryToken]
    public async Task<IActionResult> AggiornaCrediti(Guid? campagnaId, Guid? cursore)
    {
        try
        {
            var (n, nuovo, altri) = await servizio.AggiornaCreditiAsync(campagnaId, cursore);
            return Json(new { elaborati = n, cursore = nuovo, altri });
        }
        catch (DomainException ex) { return BadRequest(new { errore = ex.Message }); }
    }

    // ---------------------------------------------------------------- Supporto

    private async Task<SchedaCampagnaForm> SchedaCampagna(Campagna? c, CampagnaForm form) => new()
    {
        Campagna = c, Form = form,
        Partner = (await db.Collaboratori.AsNoTracking().Where(x => x.Attivo && x.Tipo == TipoCollaboratore.Partner).OrderBy(x => x.Nome)
            .Select(x => new { x.Id, x.Nome }).ToListAsync()).Select(x => (x.Id, x.Nome)).ToList(),
    };

    private async Task<ModificaElementoViewModel?> ModelloModifica(AmbitoCampagna ambito, Guid id)
    {
        switch (ambito)
        {
            case AmbitoCampagna.Campagna:
                if (await db.Campagne.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) is not { } c) return null;
                return new ModificaElementoViewModel { Ambito = ambito, Elemento = c, CampagnaId = c.Id, FormCampagna = CampagnaForm.Da(c) };
            case AmbitoCampagna.Lotto:
                if (await db.LottiCodici.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) is not { } l) return null;
                return new ModificaElementoViewModel { Ambito = ambito, Elemento = l, CampagnaId = l.CampagnaId, Lotto = l };
            default:
                if (await db.CodiciCampagna.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) is not { } k) return null;
                var lotto = await db.LottiCodici.AsNoTracking().FirstAsync(x => x.Id == k.LottoId);
                return new ModificaElementoViewModel { Ambito = ambito, Elemento = k, CampagnaId = lotto.CampagnaId, Lotto = lotto };
        }
    }

    /// <summary>Date dal form (ora locale italiana) in UTC.</summary>
    private static DateTime? Utc(DateTime? locale) =>
        locale is { } d ? TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(d, DateTimeKind.Unspecified), Fuso) : null;

    private static readonly TimeZoneInfo Fuso = TimeZoneInfo.TryFindSystemTimeZoneById("Europe/Rome", out var tz) ? tz : TimeZoneInfo.Utc;

    private IActionResult Torna(string? ritorno) => Url.IsLocalUrl(ritorno) ? LocalRedirect(ritorno!) : RedirectToAction(nameof(Index));

    private FileContentResult Csv(string contenuto, string nome)
    {
        Response.Headers.CacheControl = "no-store";
        return File(Encoding.UTF8.GetBytes(contenuto), "text/csv; charset=utf-8", nome);
    }
}
