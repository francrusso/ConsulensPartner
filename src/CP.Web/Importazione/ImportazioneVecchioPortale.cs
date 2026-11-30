using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using CP.Domain.Accessi;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.Registro;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Infrastructure.Archivio;
using CP.Infrastructure.Identity;
using CP.Infrastructure.Persistence;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CP.Web.Importazione;

/// <summary>Una riga che non entra, con il motivo.</summary>
public sealed record Scarto(string Tabella, int Riga, string? Id, string Motivo);

/// <summary>Un file privato del vecchio portale, già decodificato e controllato.</summary>
public sealed record FileImportato(string ChiaveVecchia, string ChiaveNuova, byte[] Contenuto, string Sha256);

/// <summary>Un utente del vecchio portale con ruolo, permessi e hash bcrypt della password (riscritto al primo accesso).</summary>
public sealed record UtenteImportato(string Id, string Nome, string Email, string? HashPassword, bool Amministratore, bool Staff, bool Partner,
    FunzioneStaff? Funzione, IReadOnlyList<PermessoStaff> Permessi, Guid? CollaboratoreId, bool Attivo, bool Confermato, DateTime CreatoIl,
    DateTime? UltimoAccessoIl);

/// <summary>Chiave dei totali di controllo: beneficiario, mese di creazione (aaaa-mm, UTC) e stato.</summary>
public sealed record ChiaveTotale(Guid Beneficiario, string Mese, StatoCommissione Stato);

/// <summary>Tutto quello che l'importazione scriverebbe, con scarti, avvisi e totali di controllo.</summary>
public sealed class PacchettoImportazione
{
    public List<Collaboratore> Collaboratori { get; } = [];
    public List<UtenteImportato> Utenti { get; } = [];
    public List<RegolaEconomica> Regole { get; } = [];
    public List<Contratto> Contratti { get; } = [];
    public List<Coupon> Coupon { get; } = [];
    public List<Vendita> Vendite { get; } = [];
    public List<Commissione> Commissioni { get; } = [];
    public List<Segnalazione> Segnalazioni { get; } = [];
    public List<Materiale> Materiali { get; } = [];
    public List<Campagna> Campagne { get; } = [];
    public List<ConsegnaCodici> Consegne { get; } = [];
    public List<LottoCodici> Lotti { get; } = [];
    public List<CodiceCampagna> Codici { get; } = [];
    public List<OperazioneCampagna> Operazioni { get; } = [];
    public List<VoceRegistro> Registro { get; } = [];
    public List<FileImportato> File { get; } = [];

    /// <summary>Righe lette per tabella, e quelle attese secondo <c>conteggi.csv</c> (se c'è).</summary>
    public Dictionary<string, int> Lette { get; } = [];
    public Dictionary<string, int> Attese { get; } = [];
    public List<Scarto> Scarti { get; } = [];
    public List<string> Avvisi { get; } = [];
    /// <summary>Somme delle commissioni non eliminate nel CSV, per beneficiario, mese e stato.</summary>
    public Dictionary<ChiaveTotale, decimal> TotaliCsv { get; } = [];

    public Dictionary<string, int> Importabili => new()
    {
        ["collaborators"] = Collaboratori.Count, ["users"] = Utenti.Count, ["payout_rules"] = Regole.Count, ["contracts"] = Contratti.Count,
        ["coupons"] = Coupon.Count, ["coupon_collaborators"] = Coupon.Sum(c => c.Associati.Count), ["coupon_platform_links"] = Coupon.Sum(c => c.Collegamenti.Count),
        ["sales"] = Vendite.Count, ["commissions"] = Commissioni.Count, ["leads"] = Segnalazioni.Count, ["materials"] = Materiali.Count,
        ["partner_campaigns"] = Campagne.Count, ["partner_code_deliveries"] = Consegne.Count, ["partner_code_batches"] = Lotti.Count,
        ["partner_campaign_codes"] = Codici.Count, ["partner_campaign_operations"] = Operazioni.Count, ["private_files"] = File.Count,
        ["audit_logs"] = Registro.Count,
    };
}

/// <summary>
/// Importazione del vecchio portale dai CSV di <c>strumenti/esporta-portale</c> (paragrafo 7 del piano): prima la prova a
/// vuoto (<see cref="LeggiAsync"/>), che converte e controlla tutto senza toccare il database; poi l'importazione vera
/// (<see cref="ImportaAsync"/>) su un database vuoto, in una sola transazione: entra tutto o niente.
/// </summary>
public sealed class ImportazioneVecchioPortale(AppDbContext db, UserManager<ApplicationUser> utenti, IArchivioDocumenti archivio,
    IDataProtectionProvider protezione)
{
    public static readonly IReadOnlyList<string> Tabelle =
    [
        "collaborators", "users", "payout_rules", "contracts", "coupons", "coupon_collaborators", "coupon_platform_links", "sales", "commissions",
        "leads", "materials", "partner_campaigns", "partner_code_deliveries", "partner_code_batches", "partner_campaign_codes",
        "partner_campaign_operations", "private_files", "audit_logs",
    ];

    // ---------------------------------------------------------------- Lettura e conversione (prova a vuoto)

    public async Task<PacchettoImportazione> LeggiAsync(string cartella, CancellationToken ct = default)
    {
        if (!Directory.Exists(cartella)) throw new DirectoryNotFoundException($"Cartella non trovata: {cartella}");
        var t = new Dictionary<string, TabellaCsv>();
        foreach (var nome in Tabelle)
        {
            var percorso = Path.Combine(cartella, $"{nome}.csv");
            if (!File.Exists(percorso)) throw new FileNotFoundException($"Manca il file {nome}.csv nella cartella dell'esportazione.");
            t[nome] = TabellaCsv.Leggi(nome, await File.ReadAllTextAsync(percorso, ct));
        }
        var p = new PacchettoImportazione();
        foreach (var (nome, tabella) in t) p.Lette[nome] = tabella.Righe.Count;
        var conteggi = Path.Combine(cartella, "conteggi.csv");
        if (File.Exists(conteggi))
            foreach (var r in TabellaCsv.Leggi("conteggi", await File.ReadAllTextAsync(conteggi, ct)).Righe)
                p.Attese[r.Obbligatorio("tabella")] = r.Intero("righe");
        else p.Avvisi.Add("conteggi.csv assente: non si può controllare di aver letto tutte le righe dell'esportazione.");

        var cifratore = protezione.CreateProtector("ConsulensPartner.CodiciCampagna");
        Converti(t, p, cifratore.Protect);
        return p;
    }

    /// <summary>La conversione vera e propria, senza I/O: separata per i test.</summary>
    internal static void Converti(IReadOnlyDictionary<string, TabellaCsv> t, PacchettoImportazione p, Func<string, string> cifra)
    {
        // Collaboratori: prima tutti gli id, poi la gerarchia (un superiore deve esserci).
        var idCollaboratori = Ids(t["collaborators"]);
        foreach (var r in t["collaborators"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "parent_id", idCollaboratori, "superiore");
                p.Collaboratori.Add(ConversioniVecchioPortale.Collaboratore(r));
            });
        var collaboratori = p.Collaboratori.Select(c => c.Id).ToHashSet();

        var emailUtenti = new Dictionary<string, string>();
        foreach (var r in t["users"].Righe)
        {
            emailUtenti[r.Obbligatorio("id")] = r.Obbligatorio("email");
            Prova(p, r, () => p.Utenti.Add(Utente(r, collaboratori, p.Avvisi)));
        }

        foreach (var r in t["payout_rules"].Righe) Prova(p, r, () => p.Regole.Add(ConversioniVecchioPortale.Regola(r)));
        var regole = p.Regole.Select(x => x.Id).ToHashSet();

        // File privati prima di contratti e materiali, che li richiamano per chiave.
        var file = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var r in t["private_files"].Righe)
            Prova(p, r, () =>
            {
                var f = FilePrivato(r);
                p.File.Add(f);
                file[f.ChiaveVecchia] = f.ChiaveNuova;
            }, r.Testo("key"));

        foreach (var r in t["contracts"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "collaborator_id", collaboratori, "collaboratore");
                Richiede(r, "payout_rule_id", regole, "regola economica");
                var c = ConversioniVecchioPortale.Contratto(r, k => file.GetValueOrDefault($"contracts/{k}"));
                if (r.Testo("signed_file_key") is { } k && c.FileFirmato is null)
                    p.Avvisi.Add($"contratto {c.Numero}: il PDF firmato ({k}) non è tra i file esportati, si importa senza.");
                p.Contratti.Add(c);
            });

        // Coupon con associati e collegamenti.
        var associati = t["coupon_collaborators"].Righe.ToLookup(r => r.Testo("coupon_id"));
        var collegamenti = t["coupon_platform_links"].Righe.ToLookup(r => r.Testo("coupon_id"));
        foreach (var r in t["coupons"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "owner_collaborator_id", collaboratori, "proprietario");
                var id = r.Obbligatorio("id");
                var a = new List<AssociazioneCoupon>();
                foreach (var x in associati[id])
                {
                    if (!collaboratori.Contains(x.Guid("collaborator_id"))) { Scarta(p, x, "collaboratore associato non importato"); continue; }
                    a.Add(ConversioniVecchioPortale.Associazione(x));
                }
                var l = new List<CollegamentoPiattaforma>();
                foreach (var x in collegamenti[id]) Prova(p, x, () => l.Add(ConversioniVecchioPortale.Collegamento(x)));
                p.Coupon.Add(ConversioniVecchioPortale.Coupon(r, a, l, p.Avvisi));
            });
        var coupon = p.Coupon.Select(c => c.Id).ToHashSet();
        foreach (var x in associati.Concat(collegamenti).SelectMany(g => g).Where(x => !Ids(x, "coupon_id", coupon)))
            Scarta(p, x, "coupon non importato");

        // Vendite: la quota rimborsata delle Stripe viene dalle commissioni del vecchio motore (A1).
        var commissioniPerVendita = t["commissions"].Righe.Where(r => r.Testo("sale_id") is not null).ToLookup(r => r.Testo("sale_id"));
        foreach (var r in t["sales"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "collaborator_id", collaboratori, "collaboratore");
                Richiede(r, "coupon_id", coupon, "coupon");
                var v = ConversioniVecchioPortale.Vendita(r, ConversioniVecchioPortale.QuotaRimborsata(commissioniPerVendita[r.Obbligatorio("id")]), p.Avvisi);
                if (v.Piattaforma == Piattaforma.Stripe && commissioniPerVendita[r.Obbligatorio("id")].Any(c => c.Testo("status") == "pending"))
                    p.Avvisi.Add($"vendita Stripe {v.IdEsterno}: base = totale con IVA finché il ricalcolo controllato non la rilegge da Stripe (A3).");
                p.Vendite.Add(v);
            });
        var vendite = p.Vendite.Select(v => v.Id).ToHashSet();

        var idCommissioni = Ids(t["commissions"]);
        foreach (var r in t["commissions"].Righe)
        {
            if (r.Testo("deleted_at") is null && NomiCommissioni.DaVecchioPortale(r.Testo("status") ?? "") is { } stato
                && Guid.TryParse(r.Testo("beneficiary_id"), out var b) && r.DataFacoltativa("created_at") is { } creata)
            {
                var chiave = new ChiaveTotale(b, creata.ToString("yyyy-MM", CultureInfo.InvariantCulture), stato);
                p.TotaliCsv[chiave] = p.TotaliCsv.GetValueOrDefault(chiave) + (r.DecimaleFacoltativo("amount") ?? 0);
            }
            Prova(p, r, () =>
            {
                Richiede(r, "sale_id", vendite, "vendita");
                Richiede(r, "beneficiary_id", collaboratori, "beneficiario");
                Richiede(r, "payout_rule_id", regole, "regola economica");
                var c = ConversioniVecchioPortale.Commissione(r);
                if (c.StornoDiId is { } s && !idCommissioni.Contains(s)) throw new FormatException("la commissione stornata non è nell'esportazione.");
                p.Commissioni.Add(c);
            });
        }
        // Una rettifica la cui commissione stornata è stata scartata non resta orfana.
        var commissioni = p.Commissioni.Select(c => c.Id).ToHashSet();
        foreach (var c in p.Commissioni.Where(c => c.StornoDiId is { } s && !commissioni.Contains(s)).ToList())
        {
            p.Commissioni.Remove(c);
            p.Scarti.Add(new Scarto("commissions", 0, c.Id.ToString(), "la commissione stornata è stata scartata"));
        }

        foreach (var r in t["leads"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "collaborator_id", collaboratori, "collaboratore");
                Richiede(r, "coupon_id", coupon, "coupon");
                p.Segnalazioni.Add(ConversioniVecchioPortale.Segnalazione(r));
            });

        foreach (var r in t["materials"].Righe)
            Prova(p, r, () => p.Materiali.Add(ConversioniVecchioPortale.Materiale(r, k => file.GetValueOrDefault($"materials/{k}"))));

        foreach (var r in t["partner_campaigns"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "partner_id", collaboratori, "partner");
                p.Campagne.Add(ConversioniVecchioPortale.Campagna(r));
            });
        var campagne = p.Campagne.Select(c => c.Id).ToHashSet();
        foreach (var r in t["partner_code_deliveries"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "campaign_id", campagne, "campagna");
                p.Consegne.Add(ConversioniVecchioPortale.Consegna(r, p.Avvisi));
            });
        var consegne = p.Consegne.Select(c => c.Id).ToHashSet();
        foreach (var r in t["partner_code_batches"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "campaign_id", campagne, "campagna");
                Richiede(r, "delivery_id", consegne, "consegna");
                p.Lotti.Add(ConversioniVecchioPortale.Lotto(r));
            });
        var lotti = p.Lotti.Select(l => l.Id).ToHashSet();
        foreach (var r in t["partner_campaign_codes"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "batch_id", lotti, "lotto");
                p.Codici.Add(ConversioniVecchioPortale.Codice(r, cifra, p.Avvisi));
            });
        var elementi = campagne.Concat(lotti).Concat(p.Codici.Select(c => c.Id)).ToHashSet();
        foreach (var r in t["partner_campaign_operations"].Righe)
            Prova(p, r, () =>
            {
                Richiede(r, "campaign_id", campagne, "campagna");
                Richiede(r, "entity_id", elementi, "elemento della campagna");
                var o = ConversioniVecchioPortale.Operazione(r);
                if (o.Stato == StatoOperazione.InAttesa)
                    p.Avvisi.Add($"operazione {o.Id} ancora in attesa nel vecchio portale: blocca le modifiche della campagna finché non la si riprova.");
                p.Operazioni.Add(o);
            });

        foreach (var r in t["audit_logs"].Righe) Prova(p, r, () => p.Registro.Add(ConversioniVecchioPortale.Voce(r, emailUtenti)));

        var usati = p.Contratti.Select(c => c.FileFirmato).Concat(p.Materiali.Select(m => m.File?.Chiave)).Where(k => k is not null).ToHashSet();
        foreach (var f in p.File.Where(f => !usati.Contains(f.ChiaveNuova)))
            p.Avvisi.Add($"file {f.ChiaveVecchia}: nessun contratto o materiale lo usa, si importa lo stesso.");
    }

    internal static UtenteImportato Utente(RigaCsv r, IReadOnlySet<Guid> collaboratori, List<string> avvisi)
    {
        var ruolo = r.Obbligatorio("role");
        var stato = r.Obbligatorio("status");
        if (stato is not ("invited" or "active" or "suspended")) throw new FormatException($"stato utente sconosciuto ({stato}).");
        if (ruolo is not ("super_admin" or "admin" or "accounting" or "support" or "partner")) throw new FormatException($"ruolo sconosciuto ({ruolo}).");
        var collaboratore = r.GuidFacoltativo("collaborator_id");
        if (collaboratore is { } c && !collaboratori.Contains(c))
        {
            avvisi.Add($"utente {r.Testo("email")}: collaboratore {c} non importato, l'utente resta senza collaboratore.");
            collaboratore = null;
        }
        var permessi = new List<PermessoStaff>();
        // Solo lo staff ha permessi propri: per i partner il vecchio portale ricopiava qui le sezioni del collaboratore (che
        // si importano dal collaboratore) e il super amministratore aveva "*" (vede già tutto).
        if (ruolo is "admin" or "accounting" or "support" && r.Json("permissions") is { ValueKind: JsonValueKind.Array } elenco)
            foreach (var x in elenco.EnumerateArray())
                if (x.ValueKind == JsonValueKind.String && PermessiStaff.DaNomeVecchioPortale(x.GetString()!) is { } perm) permessi.Add(perm);
                else avvisi.Add($"utente {r.Testo("email")}: permesso {x} sconosciuto, ignorato.");
        var hash = r.Testo("password_hash");
        if (hash is not null && !hash.StartsWith("$2", StringComparison.Ordinal)) throw new FormatException("hash della password non bcrypt.");
        var superAdmin = ruolo == "super_admin";
        var partner = ruolo == "partner";
        return new UtenteImportato(r.Guid("id").ToString(), r.Obbligatorio("name"), r.Obbligatorio("email").Trim().ToLowerInvariant(),
            stato == "invited" ? null : hash, superAdmin, !partner, partner, PermessiStaff.FunzioneDaRuoloVecchioPortale(ruolo),
            superAdmin || partner ? [] : permessi.Distinct().ToList(), partner ? collaboratore : null, stato != "suspended", stato == "active",
            r.Data("created_at"), r.DataFacoltativa("last_login_at"));
    }

    internal static FileImportato FilePrivato(RigaCsv r)
    {
        var chiave = r.Obbligatorio("key");
        byte[] contenuto;
        try { contenuto = Convert.FromBase64String(r.Obbligatorio("content_base64")); }
        catch (FormatException) { throw new FormatException("contenuto base64 non valido."); }
        var nuova = ConversioniVecchioPortale.ChiaveArchivio(chiave);
        var estensione = Path.GetExtension(nuova);
        // Un contratto firmato digitalmente (.p7m, CAdES) caricato come ".pdf" nel vecchio portale: si tiene la busta firmata
        // e la chiave prende l'estensione giusta.
        var contratto = nuova.StartsWith("contratti/", StringComparison.Ordinal);
        if (contratto && estensione is ".pdf" or DocumentiFirmati.EstensioneP7m && !FormatiMateriale.FirmaPdf(contenuto)
            && DocumentiFirmati.PdfDaP7m(contenuto) is not null)
            return new FileImportato(chiave, Path.ChangeExtension(nuova, DocumentiFirmati.EstensioneP7m), contenuto, Convert.ToHexStringLower(SHA256.HashData(contenuto)));
        if (!FormatiMateriale.ContenutoValido(estensione, contenuto.AsSpan(0, Math.Min(contenuto.Length, 16))))
            throw new FormatException($"il contenuto non è un file {estensione} valido.");
        return new FileImportato(chiave, nuova, contenuto, Convert.ToHexStringLower(SHA256.HashData(contenuto)));
    }

    private static HashSet<Guid> Ids(TabellaCsv t) =>
        t.Righe.Select(r => Guid.TryParse(r.Testo("id"), out var g) ? g : Guid.Empty).Where(g => g != Guid.Empty).ToHashSet();

    private static bool Ids(RigaCsv r, string colonna, HashSet<Guid> validi) => Guid.TryParse(r.Testo(colonna), out var g) && validi.Contains(g);

    /// <summary>Un riferimento facoltativo deve puntare a una riga importata; altrimenti la riga si scarta.</summary>
    private static void Richiede(RigaCsv r, string colonna, IReadOnlySet<Guid> validi, string cosa)
    {
        if (r.GuidFacoltativo(colonna) is { } id && !validi.Contains(id)) throw new FormatException($"{cosa} {id} non importato.");
    }

    private static void Prova(PacchettoImportazione p, RigaCsv r, Action azione, string? id = null)
    {
        try { azione(); }
        catch (Exception ex) when (ex is FormatException or Domain.Common.DomainException or ArgumentException or JsonException or InvalidOperationException)
        {
            Scarta(p, r, ex.Message, id);
        }
    }

    private static void Scarta(PacchettoImportazione p, RigaCsv r, string motivo, string? id = null)
    {
        string? chiave = id;
        try { chiave ??= r.TestoSeC("id"); } catch (FormatException) { }
        p.Scarti.Add(new Scarto(r.Tabella, r.Numero, chiave, motivo));
    }

    // ---------------------------------------------------------------- Importazione vera

    /// <summary>
    /// Scrive il pacchetto su un database senza dati: prima i file nell'archivio, poi tutto il resto in una transazione.
    /// Se qualcosa va storto non resta nulla, nemmeno i file. Un utente con la stessa email di uno già presente (il super
    /// amministratore creato all'avvio) non si duplica: resta quello che c'è.
    /// </summary>
    public async Task ImportaAsync(PacchettoImportazione p, CancellationToken ct = default)
    {
        if (p.Scarti.Count > 0) throw new InvalidOperationException($"Ci sono {p.Scarti.Count} righe scartate: correggile prima di importare.");
        if (await db.Collaboratori.AnyAsync(ct) || await db.Coupon.AnyAsync(ct) || await db.Vendite.AnyAsync(ct) || await db.Commissioni.AnyAsync(ct)
            || await db.RegoleEconomiche.AnyAsync(ct) || await db.Contratti.AnyAsync(ct) || await db.Materiali.AnyAsync(ct)
            || await db.Segnalazioni.AnyAsync(ct) || await db.Campagne.AnyAsync(ct))
            throw new InvalidOperationException("Il database contiene già dati: l'importazione si fa una volta sola, su un database vuoto.");

        var scritti = new List<string>();
        try
        {
            foreach (var f in p.File)
            {
                await using var flusso = new MemoryStream(f.Contenuto, writable: false);
                await archivio.SalvaAsync(f.ChiaveNuova, flusso, ct);
                scritti.Add(f.ChiaveNuova);
            }

            // Su SQL Server i nuovi tentativi automatici vogliono la transazione dentro la strategia di esecuzione (aperta a
            // mano, EF la rifiuta al primo salvataggio). Se la connessione cade a metà si riparte da capo, con il contesto vuoto.
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
            {
                db.ChangeTracker.Clear();
                var avvisi = new List<string>();
                await using var transazione = await db.Database.BeginTransactionAsync(ct);
                db.Collaboratori.AddRange(p.Collaboratori);
                db.RegoleEconomiche.AddRange(p.Regole);
                db.Contratti.AddRange(p.Contratti);
                db.Coupon.AddRange(p.Coupon);
                db.Vendite.AddRange(p.Vendite);
                db.Commissioni.AddRange(p.Commissioni);
                db.Segnalazioni.AddRange(p.Segnalazioni);
                db.Materiali.AddRange(p.Materiali);
                db.Campagne.AddRange(p.Campagne);
                db.ConsegneCodici.AddRange(p.Consegne);
                db.LottiCodici.AddRange(p.Lotti);
                db.CodiciCampagna.AddRange(p.Codici);
                db.OperazioniCampagna.AddRange(p.Operazioni);
                db.Registro.AddRange(p.Registro);
                await db.SaveChangesAsync(ct);

                foreach (var u in p.Utenti)
                {
                    if (await utenti.FindByEmailAsync(u.Email) is not null)
                    {
                        avvisi.Add($"utente {u.Email}: esiste già (creato all'avvio), resta quello.");
                        continue;
                    }
                    var utente = new ApplicationUser
                    {
                        Id = u.Id, UserName = u.Email, Email = u.Email, EmailConfirmed = u.Confermato, Nome = u.Nome, Attivo = u.Attivo,
                        CollaboratoreId = u.CollaboratoreId, Funzione = u.Funzione, CreatoIl = u.CreatoIl, UltimoAccessoIl = u.UltimoAccessoIl,
                        PasswordHash = u.HashPassword, LockoutEnabled = true,
                    };
                    Controlla(await utenti.CreateAsync(utente), u.Email);
                    var ruoli = new List<string>();
                    if (u.Amministratore) ruoli.Add(Ruoli.Amministratore);
                    if (u.Staff) ruoli.Add(Ruoli.Staff);
                    if (u.Partner) ruoli.Add(Ruoli.Partner);
                    Controlla(await utenti.AddToRolesAsync(utente, ruoli), u.Email);
                    if (u.Permessi.Count > 0)
                        Controlla(await utenti.AddClaimsAsync(utente, u.Permessi.Select(x => new Claim(ClaimsPersonalizzati.Permesso, x.ToString()))), u.Email);
                }
                await transazione.CommitAsync(ct);
                p.Avvisi.AddRange(avvisi);
            });
        }
        catch
        {
            db.ChangeTracker.Clear();
            foreach (var k in scritti)
                try { await archivio.EliminaAsync(k, CancellationToken.None); } catch (IOException) { }
            throw;
        }
    }

    private static void Controlla(IdentityResult esito, string email)
    {
        if (!esito.Succeeded) throw new InvalidOperationException($"Utente {email}: {string.Join(" ", esito.Errors.Select(e => e.Description))}");
    }

    // ---------------------------------------------------------------- Controlli dopo l'importazione

    /// <summary>
    /// Controlli del paragrafo 7: righe per tabella nel database, somme delle commissioni per beneficiario, mese e stato
    /// uguali al centesimo a quelle del CSV, file dell'archivio leggibili e con lo stesso SHA-256.
    /// </summary>
    public async Task<List<string>> ControllaAsync(PacchettoImportazione p, CancellationToken ct = default)
    {
        var errori = new List<string>();
        void Uguale(string tabella, int atteso, int trovato)
        {
            if (atteso != trovato) errori.Add($"{tabella}: {trovato} righe nel database invece di {atteso}.");
        }
        Uguale("collaborators", p.Collaboratori.Count, await db.Collaboratori.CountAsync(ct));
        Uguale("payout_rules", p.Regole.Count, await db.RegoleEconomiche.CountAsync(ct));
        Uguale("contracts", p.Contratti.Count, await db.Contratti.CountAsync(ct));
        Uguale("coupons", p.Coupon.Count, await db.Coupon.CountAsync(ct));
        Uguale("sales", p.Vendite.Count, await db.Vendite.CountAsync(ct));
        Uguale("commissions", p.Commissioni.Count, await db.Commissioni.CountAsync(ct));
        Uguale("leads", p.Segnalazioni.Count, await db.Segnalazioni.CountAsync(ct));
        Uguale("materials", p.Materiali.Count, await db.Materiali.CountAsync(ct));
        Uguale("partner_campaigns", p.Campagne.Count, await db.Campagne.CountAsync(ct));
        Uguale("partner_code_batches", p.Lotti.Count, await db.LottiCodici.CountAsync(ct));
        Uguale("partner_campaign_codes", p.Codici.Count, await db.CodiciCampagna.CountAsync(ct));
        var idUtenti = p.Utenti.Select(u => u.Id).ToList();
        var emailUtenti = p.Utenti.Select(u => u.Email.ToUpperInvariant()).ToList();
        Uguale("users", p.Utenti.Count, await db.Users.CountAsync(u => idUtenti.Contains(u.Id) || emailUtenti.Contains(u.NormalizedEmail!), ct));

        // SQLite non somma i decimali: le somme si fanno in memoria.
        var nelDb = (await db.Commissioni.AsNoTracking().Where(c => c.EliminataIl == null)
                .Select(c => new { c.BeneficiarioId, c.CreatoIl, c.Stato, c.Importo }).ToListAsync(ct))
            .GroupBy(c => new ChiaveTotale(c.BeneficiarioId, c.CreatoIl.ToString("yyyy-MM", CultureInfo.InvariantCulture), c.Stato))
            .ToDictionary(g => g.Key, g => g.Sum(c => c.Importo));
        foreach (var chiave in p.TotaliCsv.Keys.Union(nelDb.Keys))
        {
            var csv = p.TotaliCsv.GetValueOrDefault(chiave);
            var trovato = nelDb.GetValueOrDefault(chiave);
            if (Math.Round(csv, 2) != Math.Round(trovato, 2))
                errori.Add($"commissioni di {chiave.Beneficiario} ({chiave.Mese}, {chiave.Stato}): {trovato:0.00} nel database invece di {csv:0.00}.");
        }

        foreach (var f in p.File)
        {
            await using var flusso = await archivio.ApriAsync(f.ChiaveNuova, ct);
            if (flusso is null) { errori.Add($"file {f.ChiaveNuova}: non si trova nell'archivio."); continue; }
            var hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(flusso, ct));
            if (hash != f.Sha256) errori.Add($"file {f.ChiaveNuova}: contenuto diverso da quello esportato.");
        }
        return errori;
    }
}
