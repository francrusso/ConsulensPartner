using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace CP.Infrastructure.Archivio;

/// <summary>
/// Archivio privato dei file (contratti firmati, materiali), fuori da wwwroot. Le chiavi sono generate dall'applicazione,
/// mai dall'utente, e i file si leggono solo passando dai controller che verificano i permessi. Come in ConsulensHr.
/// </summary>
public interface IArchivioDocumenti
{
    Task SalvaAsync(string chiave, Stream contenuto, CancellationToken ct = default);
    /// <summary>Il file, oppure null se non esiste.</summary>
    Task<Stream?> ApriAsync(string chiave, CancellationToken ct = default);
    Task EliminaAsync(string chiave, CancellationToken ct = default);
}

public sealed class OpzioniArchivio
{
    /// <summary>Cartella dei documenti su disco, fuori da wwwroot.</summary>
    public string Percorso { get; set; } = "";
}

/// <summary>Chiavi valide: cartella e nome generati dall'app (lettere, cifre, trattini), con un'estensione ammessa.</summary>
public static partial class ChiaviArchivio
{
    [GeneratedRegex(@"^[a-z]+/[A-Za-z0-9\-]+\.(pdf|p7m|png|jpg|jpeg|webp|doc|docx|xls|xlsx|ppt|pptx|zip)$")]
    private static partial Regex Valida();

    public static string Controlla(string chiave) =>
        Valida().IsMatch(chiave) ? chiave : throw new ArgumentException("Chiave di archivio non valida.", nameof(chiave));

    /// <summary>Chiave nuova per un file della cartella indicata, con l'estensione data (es. ".pdf").</summary>
    public static string Nuova(string cartella, string estensione) => Controlla($"{cartella}/{Guid.NewGuid():N}{estensione.ToLowerInvariant()}");
}

internal sealed class ArchivioSuDisco(IOptions<OpzioniArchivio> opzioni) : IArchivioDocumenti
{
    private string Percorso(string chiave)
    {
        ChiaviArchivio.Controlla(chiave);
        var radice = Path.GetFullPath(opzioni.Value.Percorso);
        var completo = Path.GetFullPath(Path.Combine(radice, chiave));
        if (!completo.StartsWith(radice + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new ArgumentException("Chiave di archivio non valida.", nameof(chiave));
        return completo;
    }

    public async Task SalvaAsync(string chiave, Stream contenuto, CancellationToken ct = default)
    {
        var percorso = Percorso(chiave);
        Directory.CreateDirectory(Path.GetDirectoryName(percorso)!);
        // Scrittura su file temporaneo e rinomina: mai un documento scritto a metà.
        var temporaneo = percorso + ".tmp";
        await using (var file = new FileStream(temporaneo, FileMode.Create, FileAccess.Write, FileShare.None))
            await contenuto.CopyToAsync(file, ct);
        File.Move(temporaneo, percorso, overwrite: false);
    }

    public Task<Stream?> ApriAsync(string chiave, CancellationToken ct = default)
    {
        var percorso = Percorso(chiave);
        return Task.FromResult<Stream?>(File.Exists(percorso)
            ? new FileStream(percorso, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true)
            : null);
    }

    public Task EliminaAsync(string chiave, CancellationToken ct = default)
    {
        var percorso = Percorso(chiave);
        if (File.Exists(percorso)) File.Delete(percorso);
        return Task.CompletedTask;
    }
}
