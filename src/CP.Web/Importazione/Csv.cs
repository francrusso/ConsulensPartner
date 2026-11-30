using System.Globalization;
using System.Text;
using System.Text.Json;

namespace CP.Web.Importazione;

/// <summary>
/// File CSV scritto da PostgreSQL (<c>COPY … TO … WITH (FORMAT csv, HEADER)</c>): virgola, virgolette doppie raddoppiate,
/// a capo anche dentro i valori tra virgolette. Un campo vuoto senza virgolette è NULL, <c>""</c> è un testo vuoto.
/// </summary>
public sealed class TabellaCsv
{
    private readonly Dictionary<string, int> _colonne;

    public string Nome { get; }
    public IReadOnlyList<string> Intestazione { get; }
    public IReadOnlyList<RigaCsv> Righe { get; }

    private TabellaCsv(string nome, IReadOnlyList<string> intestazione, List<string?[]> valori)
    {
        Nome = nome;
        Intestazione = intestazione;
        _colonne = intestazione.Select((c, i) => (c, i)).ToDictionary(x => x.c, x => x.i, StringComparer.Ordinal);
        Righe = valori.Select((v, i) => new RigaCsv(this, v, i + 2)).ToList();
    }

    public bool Ha(string colonna) => _colonne.ContainsKey(colonna);

    internal int Indice(string colonna) =>
        _colonne.TryGetValue(colonna, out var i) ? i : throw new FormatException($"{Nome}: manca la colonna \"{colonna}\".");

    public static TabellaCsv Leggi(string nome, string testo)
    {
        var record = Analizza(testo);
        if (record.Count == 0) throw new FormatException($"{nome}: file vuoto, manca l'intestazione.");
        var intestazione = record[0].Select(c => c ?? "").ToList();
        if (intestazione.Distinct().Count() != intestazione.Count) throw new FormatException($"{nome}: colonne ripetute nell'intestazione.");
        var righe = record.Skip(1).ToList();
        for (var i = 0; i < righe.Count; i++)
            if (righe[i].Length != intestazione.Count)
                throw new FormatException($"{nome}, riga {i + 2}: {righe[i].Length} valori invece di {intestazione.Count}.");
        return new TabellaCsv(nome, intestazione, righe);
    }

    /// <summary>Divide il testo in record; null per i campi vuoti senza virgolette.</summary>
    internal static List<string?[]> Analizza(string testo)
    {
        var record = new List<string?[]>();
        var campi = new List<string?>();
        var campo = new StringBuilder();
        var virgolettato = false;
        var dentro = false;
        var i = testo.Length > 0 && testo[0] == '﻿' ? 1 : 0;

        void ChiudiCampo()
        {
            campi.Add(campo.Length == 0 && !virgolettato ? null : campo.ToString());
            campo.Clear();
            virgolettato = false;
        }

        void ChiudiRecord()
        {
            ChiudiCampo();
            record.Add([.. campi]);
            campi.Clear();
        }

        var inizioRecord = true;
        for (; i < testo.Length; i++)
        {
            var c = testo[i];
            if (dentro)
            {
                if (c == '"')
                {
                    if (i + 1 < testo.Length && testo[i + 1] == '"') { campo.Append('"'); i++; }
                    else dentro = false;
                }
                else campo.Append(c);
                continue;
            }
            switch (c)
            {
                case '"':
                    if (campo.Length > 0) throw new FormatException("Virgolette nel mezzo di un valore non virgolettato.");
                    dentro = true;
                    virgolettato = true;
                    inizioRecord = false;
                    break;
                case ',':
                    ChiudiCampo();
                    inizioRecord = false;
                    break;
                case '\r':
                    break;
                case '\n':
                    if (!inizioRecord || campi.Count > 0 || campo.Length > 0 || virgolettato) ChiudiRecord();
                    inizioRecord = true;
                    break;
                default:
                    campo.Append(c);
                    inizioRecord = false;
                    break;
            }
        }
        if (dentro) throw new FormatException("Il file finisce dentro un valore tra virgolette.");
        if (!inizioRecord || campi.Count > 0 || campo.Length > 0 || virgolettato) ChiudiRecord();
        return record;
    }
}

/// <summary>Una riga del CSV, con letture tipizzate dei valori come li scrive PostgreSQL.</summary>
public sealed class RigaCsv(TabellaCsv tabella, string?[] valori, int numero)
{
    /// <summary>Numero della riga nel file (l'intestazione è la riga 1).</summary>
    public int Numero { get; } = numero;
    public string Tabella => tabella.Nome;

    public string? Testo(string colonna) => valori[tabella.Indice(colonna)];

    /// <summary>Colonna facoltativa: null anche se manca (esportazioni di versioni precedenti dello schema).</summary>
    public string? TestoSeC(string colonna) => tabella.Ha(colonna) ? valori[tabella.Indice(colonna)] : null;

    public string Obbligatorio(string colonna) =>
        Testo(colonna) ?? throw new FormatException($"\"{colonna}\" mancante.");

    public Guid Guid(string colonna) =>
        System.Guid.TryParse(Obbligatorio(colonna), out var g) ? g : throw new FormatException($"\"{colonna}\" non è un UUID.");

    public Guid? GuidFacoltativo(string colonna) =>
        Testo(colonna) is { } t ? System.Guid.TryParse(t, out var g) ? g : throw new FormatException($"\"{colonna}\" non è un UUID.") : null;

    public bool Booleano(string colonna) => Obbligatorio(colonna) switch
    {
        "t" or "true" => true,
        "f" or "false" => false,
        var v => throw new FormatException($"\"{colonna}\": valore booleano non valido ({v})."),
    };

    public int Intero(string colonna) =>
        int.TryParse(Obbligatorio(colonna), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException($"\"{colonna}\" non è un intero.");

    public int? InteroFacoltativo(string colonna) =>
        Testo(colonna) is { } t ? int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException($"\"{colonna}\" non è un intero.") : null;

    public decimal Decimale(string colonna) =>
        DecimaleFacoltativo(colonna) ?? throw new FormatException($"\"{colonna}\" mancante.");

    public decimal? DecimaleFacoltativo(string colonna) =>
        Testo(colonna) is { } t ? decimal.TryParse(t, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException($"\"{colonna}\" non è un numero.") : null;

    public DateTime Data(string colonna) => DataFacoltativa(colonna) ?? throw new FormatException($"\"{colonna}\" mancante.");

    /// <summary><c>timestamptz</c> in formato ISO (<c>2026-11-30 09:00:00.123+00</c>), come istante UTC.</summary>
    public DateTime? DataFacoltativa(string colonna) => Testo(colonna) is { } t ? Istante(t) ?? throw new FormatException($"\"{colonna}\" non è una data.") : null;

    /// <summary>JSON della colonna (jsonb), oppure null.</summary>
    public JsonElement? Json(string colonna)
    {
        if (Testo(colonna) is not { } t) return null;
        try { return JsonDocument.Parse(t).RootElement.Clone(); }
        catch (JsonException) { throw new FormatException($"\"{colonna}\" non è JSON valido."); }
    }

    public static DateTime? Istante(string t)
    {
        var testo = t.Trim();
        // PostgreSQL scrive il fuso come "+00" o "+01:30": lo si porta alla forma "+00:00".
        if (testo.Length > 3 && (testo[^3] == '+' || testo[^3] == '-') && char.IsDigit(testo[^1]) && char.IsDigit(testo[^2])) testo += ":00";
        return DateTimeOffset.TryParse(testo, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) ? d.UtcDateTime : null;
    }
}
