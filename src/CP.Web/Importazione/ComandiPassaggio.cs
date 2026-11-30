using System.Globalization;
using System.Text;
using CP.Web.Infrastruttura;

namespace CP.Web.Importazione;

/// <summary>
/// Comandi del passaggio dal vecchio portale, lanciati con <c>dotnet run --project src/CP.Web -- &lt;comando&gt;</c> invece del
/// sito (paragrafi 7 e 9 del piano):
/// <list type="bullet">
/// <item><c>importa &lt;cartella&gt; [--prova] [--rapporto &lt;file&gt;]</c>: legge i CSV di <c>strumenti/esporta-portale</c>; con
/// <c>--prova</c> scrive solo il rapporto, altrimenti importa su un database vuoto e ricontrolla tutto.</item>
/// <item><c>confronta-motore [--rapporto &lt;file.csv&gt;]</c>: ricalcola in sola lettura tutte le vendite e le confronta con le
/// commissioni importate.</item>
/// <item><c>ricalcola-in-attesa [--applica] [--rapporto &lt;file.csv&gt;]</c>: ricalcolo controllato delle commissioni in attesa
/// (A3); senza <c>--applica</c> mostra solo cosa cambierebbe.</item>
/// </list>
/// </summary>
public static class ComandiPassaggio
{
    public static readonly IReadOnlyList<string> Nomi = ["importa", "confronta-motore", "ricalcola-in-attesa"];

    public static bool Riconosce(string[] args) => args.Length > 0 && Nomi.Contains(args[0]);

    public static async Task<int> EseguiAsync(IServiceProvider servizi, string[] args, TextWriter? uscita = null)
    {
        uscita ??= Console.Out;
        await using var scope = servizi.CreateAsyncScope();
        try
        {
            return args[0] switch
            {
                "importa" => await ImportaAsync(scope.ServiceProvider, args, uscita),
                "confronta-motore" => await ConfrontaAsync(scope.ServiceProvider, args, uscita),
                _ => await RicalcolaAsync(scope.ServiceProvider, args, uscita),
            };
        }
        catch (Exception ex) when (ex is IOException or FormatException or InvalidOperationException or UnauthorizedAccessException)
        {
            await uscita.WriteLineAsync($"ERRORE: {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> ImportaAsync(IServiceProvider s, string[] args, TextWriter uscita)
    {
        var cartella = args.Skip(1).FirstOrDefault(a => !a.StartsWith("--", StringComparison.Ordinal))
                       ?? throw new InvalidOperationException("Uso: importa <cartella> [--prova] [--rapporto <file>]");
        var prova = args.Contains("--prova");
        var percorsoRapporto = Opzione(args, "--rapporto") ?? Path.Combine(cartella, prova ? "rapporto-prova.txt" : "rapporto-importazione.txt");
        var importazione = s.GetRequiredService<ImportazioneVecchioPortale>();

        var pacchetto = await importazione.LeggiAsync(cartella);
        var rapporto = Rapporto(pacchetto, prova);
        List<string>? controlli = null;
        var esito = 0;
        if (prova) rapporto.AppendLine("Prova a vuoto: il database non è stato toccato.");
        else if (pacchetto.Scarti.Count > 0)
        {
            rapporto.AppendLine($"Importazione NON eseguita: {pacchetto.Scarti.Count} righe scartate.");
            esito = 2;
        }
        else
        {
            await importazione.ImportaAsync(pacchetto);
            controlli = await importazione.ControllaAsync(pacchetto);
            rapporto.AppendLine();
            rapporto.AppendLine("Controlli dopo l'importazione");
            if (controlli.Count == 0) rapporto.AppendLine("  Tutto torna: righe, totali delle commissioni e file.");
            foreach (var c in controlli) rapporto.AppendLine($"  ! {c}");
            esito = controlli.Count == 0 ? 0 : 3;
        }
        if (pacchetto.Attese.Any(a => pacchetto.Lette.GetValueOrDefault(a.Key) != a.Value)) esito = Math.Max(esito, 2);
        await File.WriteAllTextAsync(percorsoRapporto, rapporto.ToString(), Encoding.UTF8);
        await uscita.WriteAsync(rapporto.ToString());
        await uscita.WriteLineAsync($"Rapporto salvato in {percorsoRapporto}");
        return esito;
    }

    internal static StringBuilder Rapporto(PacchettoImportazione p, bool prova)
    {
        var r = new StringBuilder();
        r.AppendLine(prova ? "Importazione del vecchio portale — PROVA A VUOTO" : "Importazione del vecchio portale");
        r.AppendLine($"Data: {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC");
        r.AppendLine();
        r.AppendLine($"{"Tabella",-30} {"Attese",8} {"Lette",8} {"Importabili",12} {"Scartate",9}");
        var importabili = p.Importabili;
        foreach (var t in ImportazioneVecchioPortale.Tabelle)
        {
            var attese = p.Attese.TryGetValue(t, out var a) ? a.ToString(CultureInfo.InvariantCulture) : "—";
            var lette = p.Lette.GetValueOrDefault(t);
            var segno = p.Attese.TryGetValue(t, out var x) && x != lette ? "  ! righe mancanti nel file" : "";
            r.AppendLine($"{t,-30} {attese,8} {lette,8} {importabili.GetValueOrDefault(t),12} {p.Scarti.Count(s => s.Tabella == t),9}{segno}");
        }
        r.AppendLine();
        r.AppendLine($"Commissioni non eliminate nel CSV: {p.TotaliCsv.Values.Sum():0.00} EUR su {p.TotaliCsv.Count} gruppi (beneficiario, mese, stato).");
        r.AppendLine($"File: {p.File.Count}, {p.File.Sum(f => (long)f.Contenuto.Length) / 1024d / 1024:0.0} MB.");
        r.AppendLine($"Utenti: {p.Utenti.Count(u => u.Amministratore)} super amministratori, {p.Utenti.Count(u => u.Staff && !u.Amministratore)} staff, "
                     + $"{p.Utenti.Count(u => u.Partner)} partner; {p.Utenti.Count(u => u.HashPassword is null)} senza password (invitati), "
                     + $"{p.Utenti.Count(u => !u.Attivo)} sospesi.");
        r.AppendLine();
        r.AppendLine($"Righe scartate: {p.Scarti.Count}");
        foreach (var s in p.Scarti) r.AppendLine($"  {s.Tabella}, riga {s.Riga}{(s.Id is null ? "" : $" ({s.Id})")}: {s.Motivo}");
        r.AppendLine();
        r.AppendLine($"Avvisi: {p.Avvisi.Count}");
        foreach (var a in p.Avvisi) r.AppendLine($"  {a}");
        return r;
    }

    private static async Task<int> ConfrontaAsync(IServiceProvider s, string[] args, TextWriter uscita)
    {
        var (vendite, differenze, errori) = await s.GetRequiredService<ServizioVendite>().ConfrontaAsync();
        var percorso = Opzione(args, "--rapporto") ?? $"confronto-motore-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv";
        var csv = new StringBuilder("piattaforma,vendita,beneficiario_id,beneficiario,importata,calcolata,stato_importata,da_spiegare,nota\r\n");
        foreach (var d in differenze)
            csv.Append(Csv(d.Piattaforma.ToString(), d.Vendita, d.BeneficiarioId.ToString(), d.Beneficiario, Importo(d.Importata), Importo(d.Calcolata),
                d.Stato?.ToString() ?? "", d.Informativa ? "no" : "sì", d.Nota));
        await File.WriteAllTextAsync(percorso, csv.ToString(), new UTF8Encoding(true));
        var daSpiegare = differenze.Count(d => !d.Informativa);
        await uscita.WriteLineAsync($"Vendite ricalcolate in sola lettura: {vendite}. Differenze da spiegare: {daSpiegare}. "
                                    + $"Informative: {differenze.Count - daSpiegare}. Errori: {errori.Count}.");
        foreach (var g in differenze.GroupBy(d => (d.Informativa, d.Nota)).OrderBy(g => g.Key.Informativa))
            await uscita.WriteLineAsync($"  {(g.Key.Informativa ? "informativa" : "DA SPIEGARE")} — {g.Key.Nota}: {g.Count()}");
        foreach (var e in errori) await uscita.WriteLineAsync($"  errore: {e}");
        await uscita.WriteLineAsync($"Dettaglio in {percorso}. Ogni differenza va spiegata prima del passaggio.");
        return daSpiegare == 0 && errori.Count == 0 ? 0 : 4;
    }

    private static async Task<int> RicalcolaAsync(IServiceProvider s, string[] args, TextWriter uscita)
    {
        var applica = args.Contains("--applica");
        var (righe, errori) = await s.GetRequiredService<ServizioVendite>().RicalcolaInAttesaAsync(applica);
        var percorso = Opzione(args, "--rapporto") ?? $"ricalcolo-in-attesa-{DateTime.UtcNow:yyyyMMdd-HHmm}.csv";
        var csv = new StringBuilder("piattaforma,vendita,commissione_id,beneficiario,importo_prima,importo_dopo,stato_prima,stato_dopo,motivo\r\n");
        foreach (var r in righe)
            csv.Append(Csv(r.Piattaforma.ToString(), r.Vendita, r.CommissioneId.ToString(), r.Beneficiario, Importo(r.ImportoPrima), Importo(r.ImportoDopo),
                r.StatoPrima?.ToString() ?? "nuova", r.StatoDopo.ToString(), r.Motivo ?? ""));
        await File.WriteAllTextAsync(percorso, csv.ToString(), new UTF8Encoding(true));
        var differenza = righe.Sum(r => r.ImportoDopo - (r.ImportoPrima ?? 0));
        await uscita.WriteLineAsync($"{(applica ? "Ricalcolo APPLICATO" : "Anteprima del ricalcolo (nulla è stato salvato)")}: {righe.Count} commissioni cambiano, "
                                    + $"differenza totale {differenza:+0.00;-0.00;0.00} EUR. Errori: {errori.Count}.");
        foreach (var e in errori) await uscita.WriteLineAsync($"  errore: {e}");
        await uscita.WriteLineAsync($"Dettaglio in {percorso}.{(applica ? "" : " Per applicarlo: ricalcola-in-attesa --applica")}");
        return errori.Count == 0 ? 0 : 4;
    }

    private static string? Opzione(string[] args, string nome)
    {
        var i = Array.IndexOf(args, nome);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static string Importo(decimal? v) => v?.ToString("0.00", CultureInfo.InvariantCulture) ?? "";

    private static string Csv(params string[] valori) =>
        string.Join(",", valori.Select(v => v.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{v.Replace("\"", "\"\"")}\"" : v)) + "\r\n";
}
