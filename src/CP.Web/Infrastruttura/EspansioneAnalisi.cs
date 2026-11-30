using System.Text.Json;
using CP.Domain.Catalogo;
using CP.Domain.RegoleEconomiche;
using CP.Infrastructure.Analisi;
using CP.Web.Controllers;

namespace CP.Web.Infrastruttura;

/// <summary>Una riga proposta dall'analisi, con il punto del contratto da cui viene e quanto il modello ne è sicuro.</summary>
public sealed record RigaAnalizzata(RigaForm Riga, string Etichetta, decimal Affidabilita, string Evidenza);

/// <summary>
/// Esito dell'analisi mostrato sopra la regola proposta: le retrocessioni lette nel contratto (sempre, anche senza catalogo)
/// e le righe della regola che ne derivano per i prodotti WooCommerce.
/// </summary>
public sealed record EsitoAnalisi(IReadOnlyList<VoceAnalisi> Voci, IReadOnlyList<RigaAnalizzata> Righe, IReadOnlyList<string> Avvisi)
{
    public int VociLette => Voci.Count;
}

/// <summary>
/// Dalle voci lette nel contratto alle righe di una regola per prodotto, come <c>expandAnalysisToProductRules</c> del vecchio
/// portale: ogni voce va sui prodotti del catalogo dello stesso servizio, solo quelli del piano indicato se ce ne sono.
/// </summary>
public static class EspansioneAnalisi
{
    /// <summary>Nomi dei piani equivalenti (Start = Easy = Basic, Plus = Pro, Premium = Business).</summary>
    private static readonly Dictionary<string, string[]> Equivalenti = new()
    {
        ["start"] = ["start", "easy", "basic"], ["easy"] = ["start", "easy", "basic"], ["basic"] = ["start", "easy", "basic"],
        ["plus"] = ["plus", "pro"], ["pro"] = ["plus", "pro"],
        ["premium"] = ["premium", "business"], ["business"] = ["premium", "business"],
    };

    public static EsitoAnalisi Espandi(AnalisiContratto analisi, IReadOnlyList<VoceCatalogo> catalogo)
    {
        var avvisi = analisi.Avvisi.ToList();
        var righe = new List<RigaAnalizzata>();
        var viste = new HashSet<string>();
        // Senza catalogo non si collega niente: un solo avviso invece di uno per servizio, gli importi restano nella tabella.
        if (catalogo.Count == 0 && analisi.Voci.Count > 0)
        {
            avvisi.Add("Catalogo WooCommerce non disponibile: le retrocessioni lette non si collegano ai prodotti. Aggiungi le righe a mano con gli importi della tabella.");
            return new EsitoAnalisi(analisi.Voci, righe, avvisi);
        }
        foreach (var v in analisi.Voci)
        {
            var voci = VociPer(v, catalogo);
            if (voci.Count == 0)
            {
                avvisi.Add($"Nessun prodotto WooCommerce trovato per {NomeServizio(v)}.");
                continue;
            }
            foreach (var voce in voci.Where(x => viste.Add(x.Chiave)))
                righe.Add(new RigaAnalizzata(Riga(v, voce), voce.Etichetta, v.Affidabilita, v.Evidenza));
        }
        return new EsitoAnalisi(analisi.Voci, righe, avvisi);
    }

    /// <summary>Il servizio del catalogo di una voce, con il piano se c'è (es. "Tenuta contabile ordinaria (Plus)").</summary>
    public static string NomeServizio(VoceAnalisi v)
    {
        var servizio = ServiziCatalogo.Noti.FirstOrDefault(s => s.Chiave == v.ServizioChiave);
        return $"{servizio?.Nome ?? v.ServizioChiave}{(v.Piano.Length > 0 ? $" ({v.Piano})" : "")}";
    }

    private static List<VoceCatalogo> VociPer(VoceAnalisi v, IReadOnlyList<VoceCatalogo> catalogo)
    {
        var delServizio = catalogo.Where(c => c.Servizio.Chiave == v.ServizioChiave).ToList();
        var parole = Parole(v.Piano);
        if (parole.Count == 0) return delServizio;
        var delPiano = delServizio.Where(c => ServiziCatalogo.Normalizza($"{c.NomeProdotto} {c.NomeVariante}") is var testo && parole.Any(testo.Contains)).ToList();
        return delPiano.Count > 0 ? delPiano : delServizio;
    }

    private static List<string> Parole(string piano)
    {
        var n = ServiziCatalogo.Normalizza(piano);
        if (n.Length == 0) return [];
        return n.Split(' ').SelectMany(p => Equivalenti.GetValueOrDefault(p) ?? [p]).Where(p => p.Length > 2).Distinct().ToList();
    }

    /// <summary>La riga: gli importi mancanti valgono 0; quelli dei rinnovi, se mancano, sono quelli della prima vendita.</summary>
    private static RigaForm Riga(VoceAnalisi v, VoceCatalogo c) => new()
    {
        ProdottoId = c.ProdottoId, VarianteId = c.VarianteId, NomeProdotto = c.NomeProdotto, NomeVariante = c.NomeVariante, Modo = v.Modo,
        Fatturazione = c.FatturazioneAutomatica ? Fatturazione.Automatica : Fatturazione.Manuale,
        VariantiJson = c.FatturazioneAutomatica
            ? JsonSerializer.Serialize(c.VariantiFatturazione.Select(x => new VarianteFatturazione(x.VarianteId, x.Etichetta, x.Mesi)).ToList())
            : null,
        Diretto = v.Diretto ?? 0, Lead = v.Lead ?? 0,
        RinnovoDiretto = v.RinnovoDiretto ?? v.Diretto ?? 0, RinnovoLead = v.RinnovoLead ?? v.Lead ?? 0,
        ReteDiretto = v.ReteDiretto ?? 0, ReteLead = v.ReteLead ?? 0,
        RinnovoReteDiretto = v.RinnovoReteDiretto ?? v.ReteDiretto ?? 0, RinnovoReteLead = v.RinnovoReteLead ?? v.ReteLead ?? 0,
        ServizioChiave = c.Servizio.Chiave, ServizioNome = c.Servizio.Nome, ServizioCategoria = c.Servizio.Categoria,
    };
}
