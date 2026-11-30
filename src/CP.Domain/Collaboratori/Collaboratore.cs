using System.Net.Mail;
using System.Text.RegularExpressions;
using CP.Domain.Common;

namespace CP.Domain.Collaboratori;

public enum TipoCollaboratore { Partner, Affiliato, Influencer }

/// <summary>Sezioni del portale che il collaboratore vede. Il server le controlla tutte, non solo l'interfaccia (anomalia A9).</summary>
public enum SezionePortale { Cruscotto, Lead, Commissioni, Servizi, Materiali, Contratti, Rete }

/// <summary>
/// Partner, affiliato o influencer. Può avere un superiore (rete): le vendite dei subordinati danno retrocessioni di rete
/// ai superiori. La gerarchia non può avere cicli. L'email è anche quella di accesso al portale (anomalia A8).
/// </summary>
public sealed partial class Collaboratore : Entity
{
    public const int LunghezzaNome = 180;
    public const int LunghezzaEmail = 320;
    public const int LunghezzaSlug = 100;

    /// <summary>Sezioni di un collaboratore nuovo: tutte tranne la rete, come nel vecchio portale.</summary>
    public static readonly IReadOnlyList<SezionePortale> SezioniPredefinite =
        [SezionePortale.Cruscotto, SezionePortale.Lead, SezionePortale.Commissioni, SezionePortale.Servizi,
         SezionePortale.Materiali, SezionePortale.Contratti];

    public string Nome { get; private set; } = "";
    public string Email { get; private set; } = "";
    public TipoCollaboratore Tipo { get; private set; }
    public Guid? SuperioreId { get; private set; }
    /// <summary>Parte finale dei link di tracciamento (lettere minuscole, numeri e trattini).</summary>
    public string? SlugTracciamento { get; private set; }
    /// <summary>
    /// Il coupon con cui vale un ordine arrivato dal link di tracciamento senza coupon. Vuoto: il suo unico coupon per i
    /// clienti, se ne ha uno solo.
    /// </summary>
    public Guid? CouponLinkId { get; private set; }
    public List<SezionePortale> Sezioni { get; private set; } = [];
    public bool Attivo { get; private set; } = true;
    /// <summary>Utente WordPress del vecchio plugin (CCM) da cui è stato importato, se c'è.</summary>
    public int? IdUtenteWordPress { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Collaboratore() { }

    public Collaboratore(string nome, string email, TipoCollaboratore tipo, IEnumerable<SezionePortale> sezioni,
        string? slug, DateTime adesso)
    {
        CreatoIl = adesso;
        Aggiorna(nome, email, tipo, sezioni, slug, adesso);
    }

    public void Aggiorna(string nome, string email, TipoCollaboratore tipo, IEnumerable<SezionePortale> sezioni, string? slug,
        DateTime adesso)
    {
        Nome = Guard.Testo(nome, "Nome", LunghezzaNome);
        Email = NormalizzaEmail(email);
        Tipo = tipo;
        SlugTracciamento = NormalizzaSlug(slug);
        var scelte = sezioni.Distinct().Order().ToList();
        if (scelte.Count == 0) throw new DomainException("Abilita almeno una sezione del portale partner.");
        Sezioni = scelte;
        AggiornatoIl = adesso;
    }

    /// <summary>
    /// Imposta il superiore. <paramref name="superioriDi"/> dà il superiore di ogni collaboratore esistente: serve a
    /// controllare che il nuovo legame non crei un ciclo (anche indiretto).
    /// </summary>
    public void ImpostaSuperiore(Guid? superioreId, IReadOnlyDictionary<Guid, Guid?> superioriDi, DateTime adesso)
    {
        if (superioreId is { } s)
        {
            if (s == Id) throw new DomainException("Un collaboratore non può essere superiore di sé stesso.");
            if (!superioriDi.ContainsKey(s)) throw new DomainException("Collaboratore superiore non trovato.");
            var visti = new HashSet<Guid>();
            Guid? cursore = s;
            while (cursore is { } c)
            {
                if (c == Id || !visti.Add(c))
                    throw new DomainException("La relazione scelta creerebbe un ciclo nella gerarchia.");
                cursore = superioriDi.GetValueOrDefault(c);
            }
        }
        SuperioreId = superioreId;
        AggiornatoIl = adesso;
    }

    public bool Vede(SezionePortale sezione) => Sezioni.Contains(sezione);

    /// <summary>Il coupon del link: deve essere suo (lo controlla chi lo imposta).</summary>
    public void ImpostaCouponLink(Guid? couponId, DateTime adesso) { CouponLinkId = couponId; AggiornatoIl = adesso; }

    public void Sospendi(DateTime adesso) { Attivo = false; AggiornatoIl = adesso; }
    public void Riattiva(DateTime adesso) { Attivo = true; AggiornatoIl = adesso; }

    /// <summary>
    /// Collega il collaboratore all'utente WordPress proprietario dei suoi coupon (sincronizzazione dei collaboratori). Un
    /// collegamento esistente non si cambia: va verificato a mano.
    /// </summary>
    public void CollegaWordPress(int idUtenteWordPress, DateTime adesso)
    {
        if (IdUtenteWordPress is { } attuale && attuale != idUtenteWordPress)
            throw new DomainException("Email già associata a un altro utente WordPress: verifica manualmente il collegamento.");
        IdUtenteWordPress = idUtenteWordPress;
        AggiornatoIl = adesso;
    }

    /// <summary>Email confermata dal collaboratore dal proprio profilo (stessa regola del salvataggio dello staff).</summary>
    public void CambiaEmail(string email, DateTime adesso) { Email = NormalizzaEmail(email); AggiornatoIl = adesso; }

    /// <summary>
    /// Id del collaboratore e di tutti i suoi subordinati, diretti e indiretti, da un elenco (id, superiore).
    /// Serve a escludere dalla scelta del superiore sé stessi e i propri subordinati.
    /// </summary>
    public static HashSet<Guid> ConSubordinati(Guid id, IEnumerable<(Guid Id, Guid? SuperioreId)> tutti)
    {
        var figli = tutti.Where(x => x.SuperioreId is not null).ToLookup(x => x.SuperioreId!.Value, x => x.Id);
        var risultato = new HashSet<Guid> { id };
        var coda = new Queue<Guid>([id]);
        while (coda.TryDequeue(out var c))
            foreach (var f in figli[c])
                if (risultato.Add(f)) coda.Enqueue(f);
        return risultato;
    }

    public static string NormalizzaEmail(string? email)
    {
        var e = Guard.Testo(email, "Email", LunghezzaEmail).ToLowerInvariant();
        if (!MailAddress.TryCreate(e, out var m) || m.Address != e || !e.Contains('.', StringComparison.Ordinal))
            throw new DomainException("Inserisci un indirizzo email valido.");
        return e;
    }

    private static string? NormalizzaSlug(string? slug)
    {
        var s = Guard.Facoltativo(slug)?.ToLowerInvariant();
        if (s is null) return null;
        if (s.Length > LunghezzaSlug || !Slug().IsMatch(s))
            throw new DomainException("Lo slug di tracciamento può contenere solo lettere minuscole, numeri e trattini.");
        return s;
    }

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
    private static partial Regex Slug();

    /// <summary>Collaboratore importato dal vecchio portale, con il suo Id originale.</summary>
    public static Collaboratore Importato(Guid id, string nome, string email, TipoCollaboratore tipo, IEnumerable<SezionePortale> sezioni,
        string? slug, Guid? superioreId, bool attivo, int? idUtenteWordPress, DateTime creatoIl, DateTime aggiornatoIl) =>
        new(nome, email, tipo, sezioni, slug, creatoIl)
        {
            Id = id, SuperioreId = superioreId, Attivo = attivo, IdUtenteWordPress = idUtenteWordPress, AggiornatoIl = aggiornatoIl,
        };
}

public static class NomiCollaboratori
{
    public static string Nome(this TipoCollaboratore t) => t switch
    {
        TipoCollaboratore.Partner => "Partner",
        TipoCollaboratore.Affiliato => "Affiliato",
        TipoCollaboratore.Influencer => "Influencer",
        _ => t.ToString(),
    };

    public static string Nome(this SezionePortale s) => s switch
    {
        SezionePortale.Cruscotto => "Cruscotto",
        SezionePortale.Lead => "Presenta lead",
        SezionePortale.Commissioni => "Commissioni",
        SezionePortale.Servizi => "Listino servizi",
        SezionePortale.Materiali => "Materiali",
        SezionePortale.Contratti => "Contratto",
        SezionePortale.Rete => "Rete",
        _ => s.ToString(),
    };

    /// <summary>Tipo del vecchio portale (<c>partner</c>, <c>affiliate</c>, <c>influencer</c>), per l'importazione.</summary>
    public static TipoCollaboratore? TipoDaVecchioPortale(string tipo) => tipo switch
    {
        "partner" => TipoCollaboratore.Partner,
        "affiliate" => TipoCollaboratore.Affiliato,
        "influencer" => TipoCollaboratore.Influencer,
        _ => null,
    };

    /// <summary>
    /// Sezioni del vecchio portale (<c>portalPermissions</c>). Un elenco vuoto lì voleva dire "tutto visibile", rete compresa:
    /// all'importazione diventa l'elenco completo, così nessuno perde sezioni.
    /// </summary>
    public static List<SezionePortale> SezioniDaVecchioPortale(IEnumerable<string> vecchie)
    {
        var mappa = new Dictionary<string, SezionePortale>
        {
            ["dashboard"] = SezionePortale.Cruscotto, ["leads"] = SezionePortale.Lead, ["commissions"] = SezionePortale.Commissioni,
            ["services"] = SezionePortale.Servizi, ["materials"] = SezionePortale.Materiali, ["contracts"] = SezionePortale.Contratti,
            ["network"] = SezionePortale.Rete,
        };
        var sezioni = vecchie.Where(mappa.ContainsKey).Select(v => mappa[v]).Distinct().Order().ToList();
        return sezioni.Count > 0 ? sezioni : [.. Enum.GetValues<SezionePortale>()];
    }
}
