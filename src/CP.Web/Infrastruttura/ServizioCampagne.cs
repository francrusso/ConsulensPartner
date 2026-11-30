using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Infrastructure.Persistence;
using CP.Infrastructure.WooCommerce;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CP.Web.Infrastruttura;

/// <summary>
/// Plugin: il protocollo dei plugin di oggi (Consulens Partner Campaigns 0.6.16). Nativa: senza PHP nostro (fase 10,
/// <c>docs/senza-php.md</c>), ogni codice è un coupon nativo di WooCommerce gestito dal portale.
/// </summary>
public enum ModalitaCampagne { Plugin, Nativa }

/// <summary>Sezione "Campagne": modalità e lunghezza della parte casuale dei codici nuovi (6 col plugin 0.6.16, 10 nativa).</summary>
public sealed class OpzioniCampagne
{
    public ModalitaCampagne Modalita { get; set; } = ModalitaCampagne.Plugin;
    public int? LunghezzaCodici { get; set; }

    public int Lunghezza => LunghezzaCodici ?? (Modalita == ModalitaCampagne.Nativa ? 10 : 6);
    public bool Nativa => Modalita == ModalitaCampagne.Nativa;
}

/// <summary>Risposta del questionario della landing: la prova da mettere nel carrello, oppure la richiesta di assistenza.</summary>
public sealed record EsitoQuestionario(bool Assistenza, string Messaggio, int? Prodotto, string Codice, int Mesi, string? Regime, bool Apertura);

public sealed record ProgressoConsegna(ConsegnaCodici Consegna, IReadOnlyDictionary<PianoRevolut, int> Generati, int GeneratiTotale, int SincronizzatiTotale)
{
    public int Totale => Consegna.Totale;
    public bool Fatta => GeneratiTotale == Totale && SincronizzatiTotale == Totale
                         && PianiRevolut.Tutti.All(p => Generati.GetValueOrDefault(p) == Consegna.Ripartizione.GetValueOrDefault(p));
}

/// <summary>
/// Campagne partner (Revolut) con il protocollo del plugin attuale <c>consulens-partner-campaigns</c> 0.6.16
/// (<c>wc/v3/consulens-campaigns/…</c>). Il portale genera i codici, ne conserva il testo cifrato e manda a WooCommerce solo
/// le impronte; il plugin gestisce checkout e prove e il portale ne rilegge l'utilizzo. Le modifiche passano da una
/// coda: valgono nel portale solo dopo la conferma di WooCommerce, una alla volta per campagna.
/// </summary>
public sealed class ServizioCampagne(AppDbContext db, IClienteWooCommerce woo, IDataProtectionProvider protezione, RegistroAttivita registro,
    TimeProvider orologio, IOptions<OpzioniCampagne> opzioni, ILogger<ServizioCampagne> logger, CampagneNative nativa, TagClientiRevolut tag)
{
    private const string Api = "consulens-campaigns";
    /// <summary>Una sola operazione alla volta per campagna in questa istanza dell'app (il database fa il resto).</summary>
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Blocchi = new();

    private DateTime Adesso => orologio.GetUtcNow().UtcDateTime;
    private IDataProtector Protettore => protezione.CreateProtector("ConsulensPartner.CodiciCampagna");

    // ---------------------------------------------------------------- Campagne

    public async Task<Campagna> CreaCampagnaAsync(Guid partnerId, string nome, ConfigurazioneCampagna configurazione)
    {
        if (!await db.Collaboratori.AnyAsync(c => c.Id == partnerId && c.Attivo && c.Tipo == TipoCollaboratore.Partner))
            throw new DomainException("Seleziona un partner attivo.");
        var campagna = new Campagna(partnerId, nome, configurazione, Adesso);
        db.Campagne.Add(campagna);
        registro.Aggiungi("campagna.creata", "campagna", campagna.Id.ToString(), dopo: new { campagna.Nome, campagna.PartnerId, campagna.Configurazione });
        await db.SaveChangesAsync();
        return campagna;
    }

    /// <summary>
    /// Modifica, attiva, disattiva, elimina o ripristina una campagna, un lotto o un codice (<c>manageCampaign</c>).
    /// L'operazione si salva in attesa e si manda a WooCommerce; se WooCommerce non risponde resta in attesa e blocca le
    /// altre modifiche della campagna finché non la si riprova.
    /// </summary>
    public async Task GestisciAsync(AmbitoCampagna ambito, Guid id, AzioneCampagna azione, DatiModifica? dati = null)
    {
        if (opzioni.Value.Nativa) { await GestisciNativaAsync(ambito, id, azione, dati); return; }
        var (oggetto, campagnaId) = await OggettoAsync(ambito, id);
        var blocco = Blocchi.GetOrAdd(campagnaId, _ => new SemaphoreSlim(1, 1));
        await blocco.WaitAsync();
        OperazioneCampagna operazione;
        try
        {
            if (await db.OperazioniCampagna.AnyAsync(o => o.CampagnaId == campagnaId && o.Stato == StatoOperazione.InAttesa))
                throw new DomainException("Completa prima la sincronizzazione della modifica in sospeso.");
            var valori = oggetto.PreparaModifica(azione, dati, Adesso);
            operazione = new OperazioneCampagna(campagnaId, oggetto, azione, valori, Adesso);
            db.OperazioniCampagna.Add(operazione);
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException) { throw new DomainException("Completa prima la sincronizzazione della modifica in sospeso."); }
        }
        finally { blocco.Release(); }
        await InviaAsync(operazione, oggetto);
    }

    /// <summary>
    /// Modalità nativa: la modifica vale subito nel portale (non c'è più la coda delle operazioni) e poi lo stato effettivo
    /// dei codici toccati va su WooCommerce. Se WooCommerce non risponde, i lotti toccati restano "in errore" e si
    /// riallineano con "Sincronizza".
    /// </summary>
    private async Task GestisciNativaAsync(AmbitoCampagna ambito, Guid id, AzioneCampagna azione, DatiModifica? dati)
    {
        var (oggetto, campagnaId) = await OggettoAsync(ambito, id);
        var valori = oggetto.PreparaModifica(azione, dati, Adesso);
        oggetto.Applica(valori, Adesso);
        registro.Aggiungi($"campagna.{ambito.ToString().ToLowerInvariant()}.{azione.ToString().ToLowerInvariant()}",
            $"campagna_{ambito.ToString().ToLowerInvariant()}", id.ToString(), dopo: valori);
        await db.SaveChangesAsync();
        var codici = ambito switch
        {
            AmbitoCampagna.Codice => await db.CodiciCampagna.Where(c => c.Id == id).ToListAsync(),
            AmbitoCampagna.Lotto => await db.CodiciCampagna.Where(c => c.LottoId == id).ToListAsync(),
            _ => await db.CodiciCampagna.Where(c => db.LottiCodici.Any(l => l.Id == c.LottoId && l.CampagnaId == campagnaId)).ToListAsync(),
        };
        foreach (var lotto in codici.GroupBy(c => c.LottoId)) await AllineaNativaAsync(lotto.Key, lotto.ToList());
    }

    private async Task AllineaNativaAsync(Guid lottoId, IReadOnlyList<CodiceCampagna> codici)
    {
        var lotto = await db.LottiCodici.FirstAsync(l => l.Id == lottoId);
        var campagna = await db.Campagne.FirstAsync(c => c.Id == lotto.CampagnaId);
        try { await nativa.AllineaAsync(campagna, new Dictionary<Guid, LottoCodici> { [lotto.Id] = lotto }, codici); }
        catch (Exception ex) when (ex is ErroreWooCommerce or DomainException)
        {
            lotto.ErroreSincronizzazione(Adesso);
            await db.SaveChangesAsync();
            throw new DomainException("Modifica salvata nel portale, ma WooCommerce non l'ha ricevuta: premi Sincronizza sui lotti in errore.");
        }
    }

    /// <summary>Rimanda a WooCommerce l'operazione rimasta in attesa (WooCommerce la riconosce: non si applica due volte).</summary>
    public async Task RiprovaAsync(Guid operazioneId)
    {
        var operazione = await db.OperazioniCampagna.FirstOrDefaultAsync(o => o.Id == operazioneId && o.Stato == StatoOperazione.InAttesa)
            ?? throw new DomainException("Operazione non disponibile.");
        var (oggetto, _) = await OggettoAsync(operazione.Ambito, operazione.OggettoId);
        await InviaAsync(operazione, oggetto);
    }

    private async Task InviaAsync(OperazioneCampagna operazione, ElementoCampagna oggetto)
    {
        var corpo = new JsonObject
        {
            ["operationId"] = operazione.Id.ToString(), ["scope"] = Scope(operazione.Ambito), ["id"] = operazione.OggettoId.ToString(),
            ["campaignId"] = operazione.CampagnaId.ToString(), ["values"] = ValoriPlugin(operazione.Ambito, operazione.Valori),
        };
        try { await woo.ScriviAsync(HttpMethod.Post, $"{Api}/manage", corpo); }
        catch (ErroreWooCommerce ex)
        {
            var definitivo = ex.Stato is HttpStatusCode.BadRequest or HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity;
            var messaggio = Messaggio(ex);
            if (definitivo) operazione.Fallita(messaggio, Adesso); else operazione.Incerta(messaggio, Adesso);
            await db.SaveChangesAsync();
            throw new DomainException(definitivo ? messaggio
                : "Modifica in sospeso: aggiorna il plugin se necessario e premi Riprova sincronizzazione. Nessuna nuova modifica è consentita finché questa operazione non è confermata.");
        }
        oggetto.Applica(operazione.Valori, Adesso);
        operazione.Completata(Adesso);
        registro.Aggiungi($"campagna.{operazione.Ambito.ToString().ToLowerInvariant()}.{operazione.Azione.ToString().ToLowerInvariant()}",
            $"campagna_{operazione.Ambito.ToString().ToLowerInvariant()}", operazione.OggettoId.ToString(), dopo: operazione.Valori);
        await db.SaveChangesAsync();
    }

    private async Task<(ElementoCampagna Oggetto, Guid CampagnaId)> OggettoAsync(AmbitoCampagna ambito, Guid id)
    {
        switch (ambito)
        {
            case AmbitoCampagna.Campagna:
                var c = await db.Campagne.FirstOrDefaultAsync(x => x.Id == id) ?? throw new DomainException("Elemento non trovato.");
                return (c, c.Id);
            case AmbitoCampagna.Lotto:
                var l = await db.LottiCodici.FirstOrDefaultAsync(x => x.Id == id) ?? throw new DomainException("Elemento non trovato.");
                return (l, l.CampagnaId);
            default:
                var k = await db.CodiciCampagna.FirstOrDefaultAsync(x => x.Id == id) ?? throw new DomainException("Elemento non trovato.");
                return (k, await db.LottiCodici.Where(x => x.Id == k.LottoId).Select(x => x.CampagnaId).FirstAsync());
        }
    }

    /// <summary>I valori come li vuole il plugin: solo le chiavi che cambiano.</summary>
    internal static JsonObject ValoriPlugin(AmbitoCampagna ambito, Modifica m)
    {
        var v = new JsonObject { ["revision"] = m.Revisione };
        if (m.Nome is { } nome) v[ambito == AmbitoCampagna.Codice ? "note" : "name"] = nome;
        if (m.Nota is { } nota) v["note"] = nota;
        if (m.Configurazione is { } c) v["config"] = Configurazione(c);
        if (m.CambiaScadenza) v["expiresAt"] = m.ScadeIl is { } s ? Iso(s) : null;
        if (m.ScadenzaPersonalizzata is { } p) v["expiresOverride"] = p;
        if (m.Attivo is { } a) v["isActive"] = a;
        if (m.CambiaEliminazione) v["deletedAt"] = m.EliminatoIl is { } e ? Iso(e) : null;
        return v;
    }

    private static JsonObject Configurazione(ConfigurazioneCampagna c) => new()
    {
        ["trialProducts"] = new JsonObject
        {
            ["forfettario"] = c.ProdottiProva.Forfettario, ["semplificato"] = c.ProdottiProva.Semplificato, ["ordinario"] = c.ProdottiProva.Ordinario,
        },
        ["openingProductId"] = c.ProdottoApertura,
        ["annualProductIds"] = new JsonArray(c.ProdottiAnnuali.Select(id => (JsonNode)id).ToArray()),
    };

    private static string Scope(AmbitoCampagna a) => a switch { AmbitoCampagna.Campagna => "campaign", AmbitoCampagna.Lotto => "batch", _ => "code" };

    // ---------------------------------------------------------------- Lotti e codici

    /// <summary>
    /// Nuovo lotto di un piano (al massimo 500 codici): codici unici anche rispetto ai lotti precedenti, testo cifrato,
    /// impronte pronte per WooCommerce. Il lotto va poi sincronizzato.
    /// </summary>
    public async Task<LottoCodici> CreaLottoAsync(Guid campagnaId, PianoRevolut piano, int quantita, DateTime? scadeIl, Guid? consegnaId = null, string? nome = null)
    {
        if (scadeIl is { } s && s <= Adesso) throw new DomainException("Scadenza non valida: scegli una data futura oppure lascia vuoto.");
        var blocco = Blocchi.GetOrAdd(campagnaId, _ => new SemaphoreSlim(1, 1));
        await blocco.WaitAsync();
        try
        {
            var campagna = await db.Campagne.FirstOrDefaultAsync(c => c.Id == campagnaId) ?? throw new DomainException("Campagna non trovata.");
            if (!campagna.Utilizzabile || await InSospesoAsync(campagnaId)) throw new DomainException("Campagna non attiva o modifica in sospeso.");
            var codici = await GeneraAsync(piano, quantita);
            var lotto = new LottoCodici(campagnaId, consegnaId, piano, codici.Count, nome, scadeIl, Adesso);
            db.LottiCodici.Add(lotto);
            db.CodiciCampagna.AddRange(codici.Select(c => new CodiceCampagna(lotto.Id, c.Impronta, c.Etichetta, Protettore.Protect(c.Codice), Adesso)));
            // Mai i codici nel registro: sono credenziali promozionali.
            registro.Aggiungi("campagna.lotto_creato", "campagna_lotto", lotto.Id.ToString(), dopo: new { quantita = codici.Count, piano = piano.ToString(), consegnaId });
            await db.SaveChangesAsync();
            return lotto;
        }
        finally { blocco.Release(); }
    }

    private async Task<List<CodiceGenerato>> GeneraAsync(PianoRevolut piano, int quantita)
    {
        var esclusi = new HashSet<string>();
        for (var tentativo = 0; tentativo < 5; tentativo++)
        {
            var codici = CodiciCampagna.Genera(piano, quantita, esclusi.Contains, opzioni.Value.Lunghezza);
            var impronte = codici.Select(c => c.Impronta).ToList();
            var occupate = await db.CodiciCampagna.Where(c => impronte.Contains(c.Impronta)).Select(c => c.Impronta).ToListAsync();
            if (occupate.Count == 0) return codici;
            esclusi.UnionWith(occupate);
        }
        throw new DomainException("Generazione codici occupata: riprova.");
    }

    private Task<bool> InSospesoAsync(Guid campagnaId) =>
        db.OperazioniCampagna.AnyAsync(o => o.CampagnaId == campagnaId && o.Stato == StatoOperazione.InAttesa);

    /// <summary>
    /// Manda il lotto a WooCommerce (<c>syncCampaignBatch</c>): solo impronte, stato effettivo di campagna, lotto e codici.
    /// Ripeterla è sicuro: il plugin salta i codici già presenti uguali.
    /// </summary>
    public async Task SincronizzaLottoAsync(Guid lottoId)
    {
        var lotto = await db.LottiCodici.FirstOrDefaultAsync(l => l.Id == lottoId) ?? throw new DomainException("Lotto non trovato.");
        try
        {
            var campagna = await db.Campagne.FirstAsync(c => c.Id == lotto.CampagnaId);
            if (await InSospesoAsync(campagna.Id)) throw new DomainException("Completa prima la modifica in sospeso.");
            if (lotto.ConsegnaId is not null && (!campagna.Utilizzabile || !lotto.Attivo || lotto.Eliminato))
                throw new DomainException("Campagna o lotto della consegna non attivo.");
            var codici = await db.CodiciCampagna.Where(c => c.LottoId == lotto.Id).ToListAsync();
            if (codici.Count is 0 or > CodiciCampagna.MassimoLotto || codici.Count != lotto.Quantita) throw new DomainException("Quantità del lotto non coerente.");
            if (opzioni.Value.Nativa)
            {
                // Coupon nativi: i collegamenti già fatti si salvano anche se un blocco successivo fallisce (catch sotto).
                try { await nativa.SincronizzaAsync(campagna, lotto, codici, Testo); }
                catch (ErroreWooCommerce ex) { throw new DomainException(Messaggio(ex)); }
                lotto.Sincronizzato(Adesso);
                registro.Aggiungi("campagna.lotto_sincronizzato", "campagna_lotto", lotto.Id.ToString(), dopo: new { quantita = codici.Count, nativa = true });
                await db.SaveChangesAsync();
                return;
            }
            if (lotto.Piano is not null) await ControllaVersioneAsync();
            var corpo = new JsonObject
            {
                ["batchId"] = lotto.Id.ToString(), ["campaignId"] = campagna.Id.ToString(), ["partnerId"] = campagna.PartnerId.ToString(),
                ["config"] = Configurazione(campagna.Configurazione), ["tier"] = lotto.Fascia.Codice(), ["revolutPlan"] = lotto.Piano?.Codice(),
                ["expiresAt"] = lotto.ScadeIl is { } s ? Iso(s) : null, ["campaignActive"] = campagna.Utilizzabile, ["batchActive"] = lotto.Attivo && !lotto.Eliminato,
                ["codes"] = new JsonArray(codici.Select(c => (JsonNode)new JsonObject
                {
                    ["id"] = c.Id.ToString(), ["digest"] = c.Impronta, ["tier"] = (c.Fascia ?? lotto.Fascia).Codice(),
                    ["expiresAt"] = c.ScadenzaEffettiva(lotto) is { } e ? Iso(e) : null, ["active"] = c.Attivo && !c.Eliminato,
                }).ToArray()),
            };
            var risposta = await Woo(() => woo.ScriviAsync(HttpMethod.Post, $"{Api}/batches", corpo));
            if (lotto.Piano is not null && !(risposta.TryGetProperty("planAware", out var p) && p.ValueKind == JsonValueKind.True))
                throw new DomainException("Aggiorna Consulens Partner Campaigns alla versione 0.6.0 prima di sincronizzare codici per piano.");
            lotto.Sincronizzato(Adesso);
            registro.Aggiungi("campagna.lotto_sincronizzato", "campagna_lotto", lotto.Id.ToString(), dopo: new { quantita = codici.Count });
            await db.SaveChangesAsync();
        }
        catch (DomainException)
        {
            lotto.ErroreSincronizzazione(Adesso);
            await db.SaveChangesAsync();
            throw;
        }
    }

    private async Task ControllaVersioneAsync()
    {
        JsonElement capacita;
        try { capacita = await woo.LeggiAsync($"{Api}/capabilities"); }
        catch (ErroreWooCommerce ex) when (ex.Stato == HttpStatusCode.NotFound)
        {
            throw new DomainException("Aggiorna Consulens Partner Campaigns alla versione 0.6.0 prima di sincronizzare codici per piano.");
        }
        catch (ErroreWooCommerce ex) { throw new DomainException(Messaggio(ex)); }
        if (!(capacita.TryGetProperty("planCodes", out var a) && a.ValueKind == JsonValueKind.True && capacita.TryGetProperty("customerLinks", out var b) && b.ValueKind == JsonValueKind.True))
            throw new DomainException("Aggiorna Consulens Partner Campaigns alla versione 0.6.0.");
    }

    /// <summary>Rilegge da WooCommerce l'utilizzo dei codici del lotto: ordini di prova, clienti, date e piani (<c>refreshPartnerBatch</c>).</summary>
    public async Task<int> AggiornaUtilizziAsync(Guid lottoId)
    {
        var lotto = await db.LottiCodici.FirstOrDefaultAsync(l => l.Id == lottoId) ?? throw new DomainException("Lotto non trovato.");
        if (opzioni.Value.Nativa)
        {
            var campagna = await db.Campagne.FirstAsync(c => c.Id == lotto.CampagnaId);
            var delLotto = await db.CodiciCampagna.Where(c => c.LottoId == lottoId).ToListAsync();
            try { await nativa.AggiornaUtilizziAsync(campagna, new Dictionary<Guid, LottoCodici> { [lotto.Id] = lotto }, delLotto); }
            catch (ErroreWooCommerce ex) { throw new DomainException(Messaggio(ex)); }
            lotto.UtilizziAggiornati(Adesso);
            await db.SaveChangesAsync();
            await tag.AssegnaAsync();
            return delLotto.Count;
        }
        var risposta = await Woo(() => woo.LeggiAsync($"{Api}/batches/{lottoId}"));
        if (!risposta.TryGetProperty("codes", out var elenco) || elenco.ValueKind != JsonValueKind.Array || elenco.GetArrayLength() > CodiciCampagna.MassimoLotto)
            throw new DomainException("Risposta codici WooCommerce non valida.");
        var codici = await db.CodiciCampagna.Where(c => c.LottoId == lottoId).ToDictionaryAsync(c => c.Id);
        var n = 0;
        foreach (var e in elenco.EnumerateArray())
        {
            if (!Guid.TryParse(e.TryGetProperty("id", out var id) ? id.GetString() : null, out var codiceId)) throw new DomainException("Codice WooCommerce non valido.");
            if (!codici.TryGetValue(codiceId, out var codice)) continue;
            codice.AggiornaUtilizzo(UtilizzoCodice.Da(e), Adesso);
            n++;
        }
        lotto.UtilizziAggiornati(Adesso);
        await db.SaveChangesAsync();
        return n;
    }

    /// <summary>Avvia la prova di un codice richiesto (attivazione esplicita dal gestionale; il checkout non la avvia).</summary>
    public async Task AttivaProvaAsync(Guid codiceId)
    {
        var codice = await db.CodiciCampagna.FirstOrDefaultAsync(c => c.Id == codiceId) ?? throw new DomainException("Codice non trovato.");
        if (opzioni.Value.Nativa)
        {
            if (!codice.Usato) throw new DomainException("La prova si avvia solo per un codice già usato in un ordine.");
            if (codice.Utilizzo.InizioProva is null) codice.AggiornaUtilizzoNativo(CampagneNative.AvviaProva(codice.Utilizzo, Adesso), Adesso);
            registro.Aggiungi("campagna.prova_attivata", "campagna_codice", codiceId.ToString());
            await db.SaveChangesAsync();
            await tag.AssegnaAsync();
            return;
        }
        var risposta = await Woo(() => woo.ScriviAsync(HttpMethod.Post, $"{Api}/codes/{codiceId}/activate",
            new { activatedAt = Adesso.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) }));
        codice.AggiornaUtilizzo(codice.Utilizzo with
        {
            InizioProva = LetturaVendite.Testo(risposta, "trialStart") ?? codice.Utilizzo.InizioProva,
            FineProva = LetturaVendite.Testo(risposta, "trialEnd") ?? codice.Utilizzo.FineProva,
        }, Adesso);
        registro.Aggiungi("campagna.prova_attivata", "campagna_codice", codiceId.ToString());
        await db.SaveChangesAsync();
    }

    // ---------------------------------------------------------------- Ordini dal webhook (modalità nativa)

    /// <summary>
    /// I codici che un ordine riguarda: quelli usati nell'ordine (riconosciuti dall'impronta) e, per le conversioni, quelli
    /// già usati dallo stesso cliente (numero cliente o email) se l'ordine contiene un piano della loro campagna. Solo in
    /// modalità nativa: col plugin prove e conversioni le segue il plugin.
    /// </summary>
    public async Task<List<CodiceCampagna>> CodiciDellOrdineAsync(JsonElement ordine, bool modifica, CancellationToken ct = default)
    {
        if (!opzioni.Value.Nativa) return [];
        var codici = modifica ? db.CodiciCampagna : db.CodiciCampagna.AsNoTracking();
        var impronte = CampagneNative.Codici(ordine).Where(CodiciCampagna.Valido).Select(CodiciCampagna.Impronta).Distinct().ToList();
        var trovati = impronte.Count == 0 ? [] : await codici.Where(c => impronte.Contains(c.Impronta)).ToListAsync(ct);

        var prodotti = CampagneNative.Righe(ordine).ToHashSet();
        var cliente = CampagneNative.Lungo(ordine, "customer_id");
        var email = CampagneNative.Email(ordine)?.Trim().ToLowerInvariant() ?? "";
        if (prodotti.Count == 0 || (cliente <= 0 && email.Length == 0)) return trovati;
        var delCliente = await codici.Where(c => c.Utilizzo.OrdineProvaId > 0
                && ((cliente > 0 && c.Utilizzo.ClienteId == cliente) || (email.Length > 0 && c.Utilizzo.ClienteEmail.ToLower() == email)))
            .ToListAsync(ct);
        if (delCliente.Count == 0) return trovati;
        var lotti = delCliente.Select(c => c.LottoId).Distinct().ToList();
        var campagne = await db.LottiCodici.AsNoTracking().Where(l => lotti.Contains(l.Id))
            .Join(db.Campagne.AsNoTracking(), l => l.CampagnaId, k => k.Id, (l, k) => new { Lotto = l.Id, k.Configurazione })
            .ToDictionaryAsync(x => x.Lotto, x => x.Configurazione, ct);
        foreach (var c in delCliente)
            if (campagne[c.LottoId].ProdottiAnnuali.Any(prodotti.Contains) && trovati.All(t => t.Id != c.Id)) trovati.Add(c);
        return trovati;
    }

    /// <summary>
    /// Un ordine arrivato dal webhook (modalità nativa): aggiorna prova e conversione dei codici che riguarda, rileggendo da
    /// WooCommerce gli ordini dello stesso cliente, poi assegna i tag delle prove appena confermate. Restituisce quanti codici
    /// ha aggiornato.
    /// </summary>
    public async Task<int> OrdineNativoAsync(JsonElement ordine, CancellationToken ct = default)
    {
        var codici = await CodiciDellOrdineAsync(ordine, modifica: true, ct);
        if (codici.Count == 0) return 0;
        var idLotti = codici.Select(c => c.LottoId).Distinct().ToList();
        var lotti = await db.LottiCodici.Where(l => idLotti.Contains(l.Id)).ToDictionaryAsync(l => l.Id, ct);
        var idCampagne = lotti.Values.Select(l => l.CampagnaId).Distinct().ToList();
        var campagne = await db.Campagne.Where(k => idCampagne.Contains(k.Id)).ToDictionaryAsync(k => k.Id, ct);
        var id = CampagneNative.Lungo(ordine, "id");
        var primaProva = codici.ToDictionary(c => c.Id, c => c.Utilizzo.OrdineProvaId);
        foreach (var gruppo in codici.GroupBy(c => lotti[c.LottoId].CampagnaId))
        {
            var k = campagne[gruppo.Key];
            var ordini = await nativa.OrdiniClienteAsync(k, CampagneNative.Lungo(ordine, "customer_id"), CampagneNative.Email(ordine), ct);
            // L'ordine del webhook c'è sempre, anche se la ricerca non lo trova ancora; la copia appena letta è più recente.
            if (ordini.All(o => CampagneNative.Lungo(o, "id") != id)) ordini.Add(ordine);
            nativa.Applica(k, lotti, gruppo.ToList(), ordini);
        }
        await db.SaveChangesAsync(ct);
        // Chi evade l'ordine in WooCommerce deve sapere se aprire la Partita IVA: la risposta del questionario diventa una
        // nota dell'ordine di prova, la prima volta che il portale lo vede (prima lo mostrava il plugin).
        foreach (var c in codici.Where(c => primaProva[c.Id] == 0 && c.Utilizzo.OrdineProvaId > 0 && c.RichiestaQuestionario is not null))
        {
            var nota = $"Richiesta Revolut: {c.RichiestaQuestionario}, regime {c.RegimeQuestionario} (dal questionario del portale).";
            try { await woo.ScriviAsync(HttpMethod.Post, $"orders/{c.Utilizzo.OrdineProvaId}/notes", new { note = nota, customer_note = false }, ct); }
            catch (ErroreWooCommerce ex) { logger.LogWarning("Nota della richiesta Revolut non scritta sull'ordine {Ordine}: {Errore}", c.Utilizzo.OrdineProvaId, ex.Message); }
        }
        await tag.AssegnaAsync(ct);
        return codici.Count;
    }

    // ---------------------------------------------------------------- Questionario della landing (modalità nativa)

    /// <summary>
    /// Il questionario della landing Revolut (decisione 8, prima <c>cpc_questionnaire_result</c> nel plugin): dal bisogno
    /// (aprire la Partita IVA o cambiare commercialista), dal regime e dal codice ricava la prova gratuita. Non prenota né
    /// consuma il codice (lo fa il checkout, dove il coupon vale una volta); ne ricorda solo la risposta. Per codici
    /// inesistenti, usati, scaduti o disattivati il messaggio è lo stesso.
    /// </summary>
    public async Task<EsitoQuestionario> QuestionarioAsync(string? codice, string? bisogno, string? scelta, CancellationToken ct = default)
    {
        const string incompleto = "Completa le risposte prima di continuare.";
        const string nonDisponibile = "Codice Revolut non disponibile, già utilizzato o scaduto. Controlla il codice ricevuto via email.";
        if (!opzioni.Value.Nativa) throw new DomainException("Questionario non disponibile.");
        var regime = bisogno == "opening"
            ? scelta switch { "company" => "semplificato", "professional" => "forfettario", "forfettario" => "forfettario", "semplificato" => "semplificato", _ => null }
            : scelta;
        if (bisogno is not ("opening" or "switch") || regime is not ("forfettario" or "semplificato" or "ordinario" or "unknown") || string.IsNullOrWhiteSpace(codice))
            throw new DomainException(incompleto);
        codice = codice.Trim().ToUpperInvariant();
        if (codice.Length > 40 || !CodiciCampagna.Valido(codice)) throw new DomainException(nonDisponibile);
        var impronta = CodiciCampagna.Impronta(codice);
        var c = await db.CodiciCampagna.FirstOrDefaultAsync(x => x.Impronta == impronta, ct);
        var l = c is null ? null : await db.LottiCodici.FirstOrDefaultAsync(x => x.Id == c.LottoId, ct);
        var k = l is null ? null : await db.Campagne.FirstOrDefaultAsync(x => x.Id == l.CampagnaId, ct);
        if (c is null || l is null || k is null || c.Usato || !c.Utilizzabile(l, k) || c.IdCouponWoo is null
            || (c.ScadenzaEffettiva(l) is { } scade && scade <= Adesso))
            throw new DomainException(nonDisponibile);
        if (regime == "unknown")
            return new EsitoQuestionario(true, "Ti aiutiamo a individuare il percorso corretto. Contatta il team Consulens prima di procedere: il tuo codice non è stato utilizzato.",
                null, codice, 0, null, false);
        var prove = k.Configurazione.ProdottiProva;
        var prodotto = regime switch { "forfettario" => prove.Forfettario, "semplificato" => prove.Semplificato, _ => prove.Ordinario };
        var mesi = regime == "forfettario" ? 6 : 3;
        var titolo = UtilizzoCodice.NomeRegime(regime) is var n ? $"Regime {n}" : "";
        var apertura = bisogno == "opening";
        c.RispostaQuestionario(apertura, regime, Adesso);
        await db.SaveChangesAsync(ct);
        return new EsitoQuestionario(false, $"{mesi} mesi di {titolo}{(apertura ? " + Apertura Partita IVA" : "")}", prodotto, codice, mesi, titolo, apertura);
    }

    /// <summary>Revoca un codice non ancora usato (WooCommerce rifiuta se è già associato a un ordine).</summary>
    public async Task RevocaAsync(Guid codiceId)
    {
        var codice = await db.CodiciCampagna.FirstOrDefaultAsync(c => c.Id == codiceId) ?? throw new DomainException("Codice non trovato.");
        if (opzioni.Value.Nativa)
        {
            if (codice.Usato) throw new DomainException("Il codice è già stato usato in un ordine: non si può revocare.");
            codice.AggiornaUtilizzo(codice.Utilizzo with { Revocato = true }, Adesso);
            registro.Aggiungi("campagna.codice_revocato", "campagna_codice", codiceId.ToString());
            await db.SaveChangesAsync();
            await AllineaNativaAsync(codice.LottoId, [codice]);
            return;
        }
        await Woo(() => woo.ScriviAsync(HttpMethod.Post, $"{Api}/codes/{codiceId}/revoke", new { }));
        codice.AggiornaUtilizzo(codice.Utilizzo with { Revocato = true }, Adesso);
        registro.Aggiungi("campagna.codice_revocato", "campagna_codice", codiceId.ToString());
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Recupera il testo dei vecchi codici (di cui c'era solo l'impronta) dal CSV scaricato a suo tempo: tutti i codici
    /// devono essere del lotto, altrimenti non cambia nulla. Non tocca benefici né utilizzi.
    /// </summary>
    public async Task<int> RecuperaCodiciAsync(Guid lottoId, string csv)
    {
        var codici = await db.CodiciCampagna.Where(c => c.LottoId == lottoId).ToListAsync();
        if (codici.Count == 0) throw new DomainException("Lotto non trovato.");
        var abbinati = CodiciCampagna.Abbina(csv, codici.Select(c => (c.Id, c.Impronta)).ToList());
        foreach (var (id, testo) in abbinati) codici.First(c => c.Id == id).Recupera(Protettore.Protect(testo), Adesso);
        registro.Aggiungi("campagna.codici_recuperati", "campagna_lotto", lottoId.ToString(), dopo: new { quantita = abbinati.Count });
        await db.SaveChangesAsync();
        return abbinati.Count;
    }

    /// <summary>Il testo del codice, se il portale lo conserva (null per i vecchi codici non recuperati).</summary>
    public string? Testo(CodiceCampagna c)
    {
        if (c.CodiceProtetto is null) return null;
        try { return Protettore.Unprotect(c.CodiceProtetto); }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            logger.LogError(ex, "Codice {Id} non decifrabile: chiavi di Data Protection cambiate?", c.Id);
            return null;
        }
    }

    /// <summary>CSV dei codici di un lotto (una colonna "codice"), da consegnare o da tenere per un eventuale recupero.</summary>
    public async Task<string> CsvLottoAsync(Guid lottoId)
    {
        var codici = await db.CodiciCampagna.AsNoTracking().Where(c => c.LottoId == lottoId).OrderBy(c => c.CreatoIl).ToListAsync();
        var testi = codici.Select(Testo).ToList();
        if (testi.Count == 0 || testi.Any(t => t is null)) throw new DomainException("Il lotto contiene codici senza testo completo: recupera prima il CSV originale.");
        return Csv([["codice"], .. testi.Select(t => new[] { t! })]);
    }

    // ---------------------------------------------------------------- Consegne

    /// <summary>Nuova consegna (o la stessa rimandata: stesso id e stessi dati non creano un doppione).</summary>
    public async Task<ConsegnaCodici> CreaConsegnaAsync(Guid id, Guid campagnaId, string nome, IReadOnlyDictionary<PianoRevolut, int> ripartizione, DateTime? scadeIl)
    {
        if (scadeIl is { } s && s <= Adesso) throw new DomainException("Scadenza non valida: scegli una data futura oppure lascia vuoto.");
        var campagna = await db.Campagne.FirstOrDefaultAsync(c => c.Id == campagnaId);
        if (campagna is null || !campagna.Utilizzabile || await InSospesoAsync(campagnaId)) throw new DomainException("Campagna non attiva o modifica in sospeso.");
        if (await db.ConsegneCodici.FirstOrDefaultAsync(c => c.Id == id) is { } esistente)
            return esistente.Uguale(campagnaId, nome, ripartizione, scadeIl) ? esistente : throw new DomainException("Identificativo consegna già utilizzato.");
        var consegna = new ConsegnaCodici(id, campagnaId, nome, ripartizione, scadeIl, Adesso);
        db.ConsegneCodici.Add(consegna);
        registro.Aggiungi("campagna.consegna_creata", "campagna_consegna", id.ToString(), dopo: new { ripartizione = consegna.Ripartizione, totale = consegna.Totale });
        await db.SaveChangesAsync();
        return consegna;
    }

    public async Task<ProgressoConsegna> ProgressoAsync(Guid id)
    {
        var consegna = await db.ConsegneCodici.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id) ?? throw new DomainException("Consegna non trovata.");
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.ConsegnaId == id).ToListAsync();
        var generati = PianiRevolut.Tutti.ToDictionary(p => p, p => lotti.Where(l => l.Piano == p).Sum(l => l.Quantita));
        return new ProgressoConsegna(consegna, generati, generati.Values.Sum(),
            lotti.Where(l => l.Sincronizzazione == StatoSincronizzazioneLotto.Sincronizzato).Sum(l => l.Quantita));
    }

    /// <summary>
    /// Un passo della consegna (<c>advanceDelivery</c>): genera il prossimo blocco da 500, oppure sincronizza il primo lotto
    /// non ancora sincronizzato. La pagina lo richiama finché la consegna è fatta; si può interrompere e riprendere.
    /// </summary>
    public async Task<ProgressoConsegna> AvanzaAsync(Guid id)
    {
        var progresso = await ProgressoAsync(id);
        if (progresso.Fatta) return progresso;
        var consegna = progresso.Consegna;
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.ConsegnaId == id).OrderBy(l => l.CreatoIl).ThenBy(l => l.Id).ToListAsync();
        if (lotti.Any(l => l.Eliminato || !l.Attivo)) throw new DomainException("Ripristina i lotti della consegna prima di proseguire.");
        if (consegna.ProssimoBlocco(progresso.Generati) is { } blocco)
        {
            var gia = progresso.Generati.GetValueOrDefault(blocco.Piano);
            await CreaLottoAsync(consegna.CampagnaId, blocco.Piano, blocco.Quantita, consegna.ScadeIl, consegna.Id,
                $"{consegna.Nome} · {blocco.Piano} · {gia + 1}–{gia + blocco.Quantita}");
        }
        else if (lotti.FirstOrDefault(l => l.Sincronizzazione != StatoSincronizzazioneLotto.Sincronizzato) is { } daSincronizzare)
            await SincronizzaLottoAsync(daSincronizzare.Id);
        return await ProgressoAsync(id);
    }

    /// <summary>CSV della consegna per Revolut: piano e codice, in inglese (<c>revolutCodesCsv</c>). Solo a consegna completa e attiva.</summary>
    public async Task<string> CsvConsegnaAsync(Guid id)
    {
        var progresso = await ProgressoAsync(id);
        if (!progresso.Fatta) throw new DomainException("Completa generazione e sincronizzazione prima di esportare.");
        var campagna = await db.Campagne.AsNoTracking().FirstAsync(c => c.Id == progresso.Consegna.CampagnaId);
        if (!campagna.Utilizzabile) throw new DomainException("Campagna non attiva: esportazione bloccata.");
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.ConsegnaId == id).ToListAsync();
        if (lotti.Any(l => l.Eliminato || !l.Attivo)) throw new DomainException("La consegna contiene lotti non attivi.");
        var idLotti = lotti.Select(l => l.Id).ToList();
        var codici = await db.CodiciCampagna.AsNoTracking().Where(c => idLotti.Contains(c.LottoId)).OrderBy(c => c.Id).ToListAsync();
        var righe = codici.Select(c => (Piano: lotti.First(l => l.Id == c.LottoId).Piano, Testo: Testo(c), Valido: c.Attivo && !c.Eliminato)).ToList();
        if (righe.Count != progresso.Totale || righe.Any(r => r.Testo is null || r.Piano is null || !r.Valido))
            throw new DomainException("La consegna non contiene tutti i codici previsti, completi e attivi.");
        return Csv([["Revolut plan", "Revolut code"], .. righe.OrderBy(r => r.Piano).Select(r => new[] { r.Piano!.Value.Nome(), r.Testo! })]);
    }

    // ---------------------------------------------------------------- Esportazioni

    /// <summary>
    /// Acquisti confermati della campagna (o del lotto, o del piano) per Revolut, in inglese (<c>partnerTrialsCsv</c>):
    /// nome, cognome, email, regime, codice e date della prova. Senza limite di righe.
    /// </summary>
    public async Task<string> CsvAcquistiAsync(Guid campagnaId, Guid? lottoId, PianoRevolut? piano, bool eliminati)
    {
        var lotti = await db.LottiCodici.AsNoTracking().Where(l => l.CampagnaId == campagnaId && (lottoId == null || l.Id == lottoId)
            && (piano == null || l.Piano == piano) && (eliminati || l.EliminatoIl == null)).Select(l => l.Id).ToListAsync();
        var codici = await db.CodiciCampagna.AsNoTracking().Where(c => lotti.Contains(c.LottoId) && (eliminati || c.EliminatoIl == null) && c.Utilizzo.OrdineProvaId > 0)
            .OrderBy(c => c.CreatoIl).ThenBy(c => c.Id).ToListAsync();
        var righe = new List<string[]> { new[] { "First name", "Last name", "Email", "Tax regime", "Revolut code", "Trial start (UTC)", "Trial end (UTC)" } };
        foreach (var c in codici.Where(c => c.Utilizzo.AcquistoConfermato))
        {
            var u = c.Utilizzo;
            var testo = Testo(c) ?? throw new DomainException("Codice completo non disponibile: recupera prima il CSV originale del lotto.");
            var regime = u.Regime switch
            {
                "forfettario" => "Flat-rate tax regime (Forfettario)",
                "semplificato" => "Simplified accounting (Semplificato)",
                "ordinario" => "Ordinary accounting (Ordinario)",
                _ => null,
            };
            if (regime is null || u.ClienteEmail.Length == 0)
                throw new DomainException("Aggiorna il plugin WooCommerce e premi «Aggiorna utilizzi» per ottenere nominativi e regime completi.");
            righe.Add([u.ClienteNomeProprio, u.ClienteCognome, u.ClienteEmail, regime, testo, DataPlugin(u.InizioProva), DataPlugin(u.FineProva)]);
        }
        return Csv(righe);
    }

    private static string DataPlugin(string? valore) =>
        valore is { Length: 19 } v && DateTime.TryParseExact(v, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ? v : "";

    // ---------------------------------------------------------------- Supporto

    private async Task<JsonElement> Woo(Func<Task<JsonElement>> chiamata)
    {
        if (!woo.Configurato) throw new DomainException("WooCommerce non è configurato.");
        try { return await chiamata(); }
        catch (ErroreWooCommerce ex) { throw new DomainException(Messaggio(ex)); }
    }

    private async Task Woo(Func<Task> chiamata)
    {
        if (!woo.Configurato) throw new DomainException("WooCommerce non è configurato.");
        try { await chiamata(); }
        catch (ErroreWooCommerce ex) { throw new DomainException(Messaggio(ex)); }
    }

    /// <summary>Il messaggio di WordPress (<c>{code, message}</c>) se c'è, altrimenti uno generico.</summary>
    internal static string Messaggio(ErroreWooCommerce ex)
    {
        if (ex.Dettaglio is { Length: > 0 } d)
        {
            try
            {
                using var doc = JsonDocument.Parse(d);
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                    return m.GetString()!;
            }
            catch (JsonException) { }
        }
        return ex.Stato is null ? ex.Message : "WooCommerce non ha confermato l'operazione. Verifica il plugin e riprova la sincronizzazione.";
    }

    private static string Iso(DateTime d) => DateTime.SpecifyKind(d, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    /// <summary>CSV UTF-8 con BOM, righe CRLF, celle tra virgolette e niente formule (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c> in testa).</summary>
    internal static string Csv(IEnumerable<IReadOnlyList<string>> righe)
    {
        static string Cella(string v)
        {
            var t = v.Length > 0 && (v.TrimStart()[..Math.Min(1, v.TrimStart().Length)] is "=" or "+" or "-" or "@") ? "'" + v : v;
            return "\"" + t.Replace("\"", "\"\"") + "\"";
        }
        var sb = new StringBuilder("﻿");
        foreach (var r in righe) sb.Append(string.Join(",", r.Select(Cella))).Append("\r\n");
        return sb.ToString();
    }
}
