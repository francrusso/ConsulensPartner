using CP.Domain.Collaboratori;
using CP.Domain.Common;

namespace CP.Domain.Materiali;

/// <summary>Chi vede un materiale: tutti, un tipo di collaboratore, oppure solo i collaboratori scelti.</summary>
public enum VisibilitaMateriale { Tutti, Partner, Affiliati, Influencer, Selezionati }

/// <summary>
/// Materiale per i collaboratori (presentazioni, listini, loghi…): un file nell'archivio oppure un link HTTPS.
/// L'eliminazione è logica: il materiale non si vede più e il file viene tolto dall'archivio.
/// </summary>
public sealed class Materiale : Entity
{
    public const int LunghezzaTitolo = 220;
    public const int LunghezzaCategoria = 80;
    public const int LunghezzaVersione = 80;

    public string Titolo { get; private set; } = "";
    public string? Descrizione { get; private set; }
    public string Categoria { get; private set; } = "";
    public string? Versione { get; private set; }
    public VisibilitaMateriale Visibilita { get; private set; }
    /// <summary>Collaboratori che lo vedono, con <see cref="VisibilitaMateriale.Selezionati"/>.</summary>
    public List<Guid> Destinatari { get; private set; } = [];
    public FileMateriale? File { get; private set; }
    public string? LinkEsterno { get; private set; }
    public bool Attivo { get; private set; } = true;
    public DateTime? EliminatoIl { get; private set; }
    public DateTime CreatoIl { get; private set; }
    public DateTime AggiornatoIl { get; private set; }

    private Materiale() { }

    public Materiale(DatiMateriale dati, FileMateriale? file, string? link, DateTime adesso)
    {
        CreatoIl = adesso;
        Aggiorna(dati, adesso);
        ImpostaRisorsa(file, link, adesso);
    }

    public void Aggiorna(DatiMateriale d, DateTime adesso)
    {
        Titolo = Guard.Testo(d.Titolo, "Titolo", LunghezzaTitolo);
        Categoria = Guard.Testo(d.Categoria, "Categoria", LunghezzaCategoria);
        Versione = Guard.Facoltativo(d.Versione) is { Length: > LunghezzaVersione } ? throw new DomainException("La versione è troppo lunga.") : Guard.Facoltativo(d.Versione);
        Descrizione = Guard.Facoltativo(d.Descrizione);
        Visibilita = d.Visibilita;
        var destinatari = d.Destinatari.Distinct().ToList();
        if (d.Visibilita == VisibilitaMateriale.Selezionati && destinatari.Count == 0)
            throw new DomainException("Scegli almeno un collaboratore autorizzato.");
        Destinatari = d.Visibilita == VisibilitaMateriale.Selezionati ? destinatari : [];
        Attivo = d.Attivo;
        AggiornatoIl = adesso;
    }

    /// <summary>Un file oppure un link HTTPS, mai entrambi.</summary>
    public void ImpostaRisorsa(FileMateriale? file, string? link, DateTime adesso)
    {
        if (file is null && string.IsNullOrWhiteSpace(link)) throw new DomainException("Carica il file del materiale oppure indica un link.");
        if (file is not null && !string.IsNullOrWhiteSpace(link)) throw new DomainException("Scegli un file oppure un link, non entrambi.");
        File = file;
        LinkEsterno = link is null ? null : LinkValido(link);
        AggiornatoIl = adesso;
    }

    public void Elimina(DateTime adesso) { Attivo = false; EliminatoIl = adesso; AggiornatoIl = adesso; }

    /// <summary>Un collaboratore eliminato non è più tra i destinatari.</summary>
    public void TogliDestinatario(Guid collaboratoreId) => Destinatari.Remove(collaboratoreId);

    /// <summary>Il collaboratore può vedere e scaricare il materiale.</summary>
    public bool VisibileA(Guid collaboratoreId, TipoCollaboratore tipo)
    {
        if (!Attivo || EliminatoIl is not null) return false;
        return Visibilita switch
        {
            VisibilitaMateriale.Tutti => true,
            VisibilitaMateriale.Selezionati => Destinatari.Contains(collaboratoreId),
            VisibilitaMateriale.Partner => tipo == TipoCollaboratore.Partner,
            VisibilitaMateriale.Affiliati => tipo == TipoCollaboratore.Affiliato,
            VisibilitaMateriale.Influencer => tipo == TipoCollaboratore.Influencer,
            _ => false,
        };
    }

    public static string LinkValido(string link) =>
        Uri.TryCreate(link.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps
            ? u.ToString() : throw new DomainException("Inserisci un link HTTPS valido.");

    /// <summary>Materiale importato dal vecchio portale, con il suo Id originale.</summary>
    public static Materiale Importato(Guid id, DatiMateriale dati, FileMateriale? file, string? link, DateTime? eliminatoIl,
        DateTime creatoIl, DateTime aggiornatoIl)
    {
        var m = new Materiale(dati, file, link, creatoIl) { Id = id, EliminatoIl = eliminatoIl };
        m.AggiornatoIl = aggiornatoIl;
        return m;
    }
}

public sealed record DatiMateriale(string Titolo, string Categoria, string? Versione, string? Descrizione,
    VisibilitaMateriale Visibilita, IReadOnlyCollection<Guid> Destinatari, bool Attivo);

/// <summary>File di un materiale nell'archivio: chiave, nome originale, tipo e dimensione.</summary>
public sealed record FileMateriale(string Chiave, string NomeOriginale, string TipoMime, long Dimensione);

/// <summary>Formati ammessi per i materiali, riconosciuti dall'estensione e dai primi byte del file.</summary>
public static class FormatiMateriale
{
    public const long DimensioneMassima = 25 * 1024 * 1024;

    private static readonly Dictionary<string, string> TipiMime = new(StringComparer.OrdinalIgnoreCase)
    {
        [".pdf"] = "application/pdf",
        [".doc"] = "application/msword",
        [".docx"] = "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        [".xls"] = "application/vnd.ms-excel",
        [".xlsx"] = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
        [".ppt"] = "application/vnd.ms-powerpoint",
        [".pptx"] = "application/vnd.openxmlformats-officedocument.presentationml.presentation",
        [".zip"] = "application/zip",
        [".png"] = "image/png",
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".webp"] = "image/webp",
    };

    public static string Accettati => string.Join(",", TipiMime.Keys);

    /// <summary>L'estensione in minuscolo se ammessa, altrimenti null.</summary>
    public static string? Estensione(string nomeFile)
    {
        var e = Path.GetExtension(nomeFile).ToLowerInvariant();
        return TipiMime.ContainsKey(e) ? e : null;
    }

    public static string TipoMime(string estensione) => TipiMime.GetValueOrDefault(estensione, "application/octet-stream");

    /// <summary>I primi byte corrispondono al formato dichiarato dall'estensione.</summary>
    public static bool ContenutoValido(string estensione, ReadOnlySpan<byte> inizio) => estensione switch
    {
        ".pdf" => FirmaPdf(inizio),
        ".png" => inizio.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]),
        ".jpg" or ".jpeg" => inizio.StartsWith((ReadOnlySpan<byte>)[0xff, 0xd8, 0xff]),
        ".webp" => inizio.Length >= 12 && inizio[..4].SequenceEqual("RIFF"u8) && inizio[8..12].SequenceEqual("WEBP"u8),
        ".docx" or ".xlsx" or ".pptx" or ".zip" => inizio.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4b, 0x03, 0x04])
            || inizio.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4b, 0x05, 0x06]) || inizio.StartsWith((ReadOnlySpan<byte>)[0x50, 0x4b, 0x07, 0x08]),
        ".doc" or ".xls" or ".ppt" => inizio.StartsWith((ReadOnlySpan<byte>)[0xd0, 0xcf, 0x11, 0xe0, 0xa1, 0xb1, 0x1a, 0xe1]),
        _ => false,
    };

    public static bool FirmaPdf(ReadOnlySpan<byte> inizio) => inizio.StartsWith("%PDF-"u8);
}

public static class NomiMateriali
{
    public static string Nome(this VisibilitaMateriale v) => v switch
    {
        VisibilitaMateriale.Tutti => "Tutti",
        VisibilitaMateriale.Partner => "Solo partner",
        VisibilitaMateriale.Affiliati => "Solo affiliati",
        VisibilitaMateriale.Influencer => "Solo influencer",
        VisibilitaMateriale.Selezionati => "Collaboratori scelti",
        _ => v.ToString(),
    };
}
