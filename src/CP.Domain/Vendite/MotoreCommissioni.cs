using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.RegoleEconomiche;

namespace CP.Domain.Vendite;

public sealed record InfoCollaboratore(string Nome, Guid? SuperioreId);

/// <summary>Tutto quello che serve al motore per una vendita. <see cref="Commissioni"/> sono quelle della vendita, da aggiornare.</summary>
public sealed class ContestoCalcolo
{
    public required Vendita Vendita { get; init; }
    public Coupon? Coupon { get; init; }
    public required IReadOnlyDictionary<Guid, InfoCollaboratore> Collaboratori { get; init; }
    public required ILookup<Guid, Contratto> Contratti { get; init; }
    public required IReadOnlyDictionary<Guid, RegolaEconomica> Regole { get; init; }
    public required List<Commissione> Commissioni { get; init; }
    /// <summary>Rettifiche già registrate per le commissioni della vendita (una sola per riferimento).</summary>
    public required List<Commissione> Rettifiche { get; init; }
    public required DateTime Adesso { get; init; }
    /// <summary>Commissioni e rettifiche nuove da salvare.</summary>
    public List<Commissione> Nuove { get; } = [];
}

/// <summary>
/// Il motore delle commissioni, porting di <c>lib/integrations/sales.ts</c> del vecchio portale. Per ogni vendita decide chi
/// riceve cosa: diretta al collaboratore della vendita (se è tra i beneficiari del coupon), di rete ai superiori e agli
/// associati del coupon. Le regole vengono dal contratto valido alla data di competenza. Le commissioni manuali, eliminate,
/// approvate o pagate non si ricalcolano mai. Correzioni rispetto al vecchio motore, decise il 27/11/2026:
/// A1 (i rimborsi restano), A2 (ordine in sospeso: commissioni sospese, non annullate), A3 (percentuale sul totale di
/// riga senza IVA e spedizione, <see cref="Vendita.Base"/>), A7 (lead dal tipo del coupon).
/// </summary>
public static class MotoreCommissioni
{
    public const string MotivoNessunContratto = "Annullata: nessun contratto con regola economica valido alla data dell'ordine.";
    public const string MotivoRegolaNonAttiva = "Annullata: la regola economica associata non è attiva.";
    public const string MotivoNoRinnovi = "Annullata: la regola economica non si applica ai rinnovi.";
    public const string MotivoNessunaTariffa = "Annullata: nessuna tariffa applicabile ai prodotti dell'ordine.";
    public const string MotivoNessunaRete = "Annullata: nessuna retrocessione di rete applicabile ai prodotti dell'ordine.";
    public const string MotivoNessunaRegolaRete = "Annullata: nessuna regola di rete valida alla data dell'ordine.";

    /// <summary>Calcola (o ricalcola) le commissioni di una vendita, a seconda del suo stato.</summary>
    public static void Calcola(ContestoCalcolo c)
    {
        var v = c.Vendita;
        var manuale = v.AttribuzioneManuale;
        if (v.CollaboratoreId is not { } collaboratoreId || (v.CouponId is null && manuale is null)) return;

        if (!v.Pagabile)
        {
            if (v.Chiusa)
            {
                var fonte = v.Piattaforma == Piattaforma.WooCommerce ? $"ordine WooCommerce {v.Stato}" : $"pagamento Stripe {v.Stato}";
                foreach (var k in c.Commissioni.Where(k => k.Automatica).ToList())
                    Riconcilia(c, k, 1, 1, $"{Prefisso(v)}:{v.Stato}:{k.BeneficiarioId}", fonte);
            }
            // A2: in sospeso o in attesa di pagamento, le commissioni restano ma sospese.
            else foreach (var k in c.Commissioni) k.Sospendi(c.Adesso);
            return;
        }

        foreach (var k in c.Commissioni.Where(k => k.Automatica)) k.Riprendi(c.Adesso);
        // A1: un rimborso totale resta tale anche se la piattaforma dice ancora "pagato". Le rettifiche delle pagate le crea
        // solo l'evento di rimborso.
        if (v.QuotaRimborsata >= 1)
        {
            foreach (var k in c.Commissioni.Where(k => k.Automatica && k.Stato is StatoCommissione.InAttesa or StatoCommissione.DaPagare))
                k.RiduciPerRimborso(1, "rimborso", "vendita interamente rimborsata", c.Adesso);
            return;
        }

        if (manuale is not null)
        {
            Rete(c, manuale.PrincipaleId, manuale.Rete, gerarchia: false);
            Diretta(c, manuale.PrincipaleId);
            return;
        }
        var (diretto, rete) = c.Coupon?.BeneficiariDi(collaboratoreId) ?? (true, []);
        Rete(c, collaboratoreId, rete, gerarchia: true);
        if (diretto) Diretta(c, collaboratoreId);
    }

    /// <summary>
    /// La vendita è passata a un altro collaboratore: le commissioni automatiche del precedente si annullano (o si
    /// rettificano, se pagate) prima del ricalcolo.
    /// </summary>
    public static void Riattribuisci(ContestoCalcolo c, Guid precedente)
    {
        var v = c.Vendita;
        foreach (var k in c.Commissioni.Where(k => k.Automatica).ToList())
            Riconcilia(c, k, 1, 1, $"reattribution:{Prefisso(v)}:{precedente}:{v.CollaboratoreId?.ToString() ?? "none"}:{k.BeneficiarioId}",
                "riattribuzione dell'ordine a un altro collaboratore");
    }

    /// <summary>Rimborso Stripe: riduce la commissione diretta, o la rettifica se è già pagata (una volta per evento).</summary>
    public static void Rimborso(ContestoCalcolo c, decimal cumulata, decimal nuova, string riferimento)
    {
        if (c.Vendita.CollaboratoreId is not { } beneficiario) return;
        var fonte = cumulata >= 1 ? "rimborso completo Stripe" : "rimborso parziale Stripe";
        if (c.Commissioni.FirstOrDefault(k => k.BeneficiarioId == beneficiario) is { } k) Riconcilia(c, k, cumulata, nuova, riferimento, fonte);
    }

    private static void Riconcilia(ContestoCalcolo c, Commissione k, decimal cumulata, decimal nuova, string riferimento, string fonte)
    {
        if (!k.Automatica || k.Stato == StatoCommissione.Annullata) return;
        cumulata = Math.Clamp(cumulata, 0, 1);
        nuova = Math.Clamp(nuova, 0, 1);
        if (cumulata <= 0 || nuova <= 0 || k.ImportoOriginale == 0) return;
        if (k.Stato == StatoCommissione.Pagata)
        {
            if (c.Rettifiche.Concat(c.Nuove).Any(r => r.BeneficiarioId == k.BeneficiarioId && r.RiferimentoStorno == riferimento)) return;
            var rettifica = Commissione.Rettifica(k, nuova, riferimento, fonte, c.Adesso);
            c.Nuove.Add(rettifica);
            return;
        }
        k.RiduciPerRimborso(cumulata, riferimento, fonte, c.Adesso);
    }

    private static void Diretta(ContestoCalcolo c, Guid beneficiarioId)
    {
        var v = c.Vendita;
        var esistente = c.Commissioni.FirstOrDefault(k => k.BeneficiarioId == beneficiarioId);
        if (esistente?.Bloccata == true) return;
        if (ContrattoValido(c, beneficiarioId)?.RegolaEconomicaId is not { } regolaId) { esistente?.AnnullaSeInAttesa(MotivoNessunContratto, c.Adesso); return; }
        if (!c.Regole.TryGetValue(regolaId, out var regola) || !regola.Attiva) { esistente?.AnnullaSeInAttesa(MotivoRegolaNonAttiva, c.Adesso); return; }
        if (regola.Tipo != TipoCalcolo.PerProdotto && v.Ricorrente && !regola.ValeAncheRinnovi) { esistente?.AnnullaSeInAttesa(MotivoNoRinnovi, c.Adesso); return; }

        var origine = Origine(c);
        decimal? importo = null;
        DettaglioCalcolo dettaglio;
        var faseVendita = v.Ricorrente ? FaseCommissione.Rinnovo : FaseCommissione.Iniziale;
        switch (regola.Tipo)
        {
            case TipoCalcolo.Fisso:
                var fisso = v.Ricorrente ? regola.ValoreRinnovo ?? regola.Importo : regola.Importo;
                importo = fisso;
                dettaglio = new DettaglioCalcolo(regola.Nome, regola.Tipo, faseVendita, origine, null, [], fisso);
                break;
            case TipoCalcolo.Percentuale:
                var percentuale = v.Ricorrente ? regola.ValoreRinnovo ?? regola.Percentuale : regola.Percentuale;
                importo = percentuale is { } p ? v.Base * p / 100 : null;
                dettaglio = new DettaglioCalcolo(regola.Nome, regola.Tipo, faseVendita, origine, null, [], percentuale);
                break;
            default:
                dettaglio = new DettaglioCalcolo(regola.Nome, regola.Tipo, faseVendita, origine, null, []);
                if (v.Piattaforma == Piattaforma.WooCommerce)
                {
                    var (totale, righe) = PerProdotto(v, regola, origine, rete: false);
                    if (righe.Count > 0)
                    {
                        importo = totale;
                        dettaglio = dettaglio with { Fase = PeriodiCommissione.Complessiva(righe.Select(r => r.Fase)), Righe = righe };
                    }
                }
                break;
        }
        if (importo is not { } calcolato || calcolato <= 0) { esistente?.AnnullaSeInAttesa(MotivoNessunaTariffa, c.Adesso); return; }
        Registra(c, esistente, beneficiarioId, regola, calcolato, TipoCommissione.Diretta, null, dettaglio);
    }

    private static void Rete(ContestoCalcolo c, Guid fonteId, IEnumerable<Guid> aggiuntivi, bool gerarchia)
    {
        var v = c.Vendita;
        if (v.Piattaforma != Piattaforma.WooCommerce || v.Righe.Count == 0 || !c.Collaboratori.TryGetValue(fonteId, out var fonte)) return;
        var origine = Origine(c);

        // Prima la catena dei superiori (senza cicli), poi gli associati del coupon o della rete manuale.
        var beneficiari = new List<Guid>();
        var visti = new HashSet<Guid> { fonteId };
        for (var superiore = gerarchia ? fonte.SuperioreId : null; superiore is { } s && visti.Add(s) && c.Collaboratori.TryGetValue(s, out var info); superiore = info.SuperioreId)
            beneficiari.Add(s);
        foreach (var id in aggiuntivi)
            if (id != fonteId && !beneficiari.Contains(id) && c.Collaboratori.ContainsKey(id)) beneficiari.Add(id);

        foreach (var beneficiarioId in beneficiari)
        {
            var esistente = c.Commissioni.FirstOrDefault(k => k.BeneficiarioId == beneficiarioId);
            if (esistente?.Bloccata == true) continue;
            if (ContrattoValido(c, beneficiarioId)?.RegolaEconomicaId is not { } regolaId || !c.Regole.TryGetValue(regolaId, out var regola)
                || !regola.Attiva || regola.Tipo != TipoCalcolo.PerProdotto)
            {
                esistente?.AnnullaSeInAttesa(MotivoNessunaRegolaRete, c.Adesso);
                continue;
            }
            var (totale, righe) = PerProdotto(v, regola, origine, rete: true);
            if (totale <= 0) { esistente?.AnnullaSeInAttesa(MotivoNessunaRete, c.Adesso); continue; }
            var dettaglio = new DettaglioCalcolo(regola.Nome, regola.Tipo, PeriodiCommissione.Complessiva(righe.Select(r => r.Fase)), origine, fonteId, righe);
            Registra(c, esistente, beneficiarioId, regola, totale, TipoCommissione.Rete, $"Retrocessione rete da {fonte.Nome}.", dettaglio);
        }
    }

    /// <summary>Crea o aggiorna la commissione; con un rimborso parziale l'importo si riduce e va riesaminato (A1).</summary>
    private static void Registra(ContestoCalcolo c, Commissione? esistente, Guid beneficiarioId, RegolaEconomica regola, decimal importo,
        TipoCommissione tipo, string? motivo, DettaglioCalcolo dettaglio)
    {
        var v = c.Vendita;
        var calcolato = Math.Round(importo, 2, MidpointRounding.AwayFromZero);
        if (v.QuotaRimborsata is > 0 and < 1 && tipo == TipoCommissione.Diretta)
        {
            dettaglio = dettaglio with { ImportoOriginale = calcolato, QuotaRimborsata = v.QuotaRimborsata };
            calcolato = Math.Round(calcolato * (1 - v.QuotaRimborsata), 2, MidpointRounding.AwayFromZero);
            motivo = "Da riesaminare: rimborso parziale Stripe.";
        }
        if (esistente is null) c.Nuove.Add(Commissione.Calcolata(v.Id, beneficiarioId, regola.Id, calcolato, v.Valuta, tipo, motivo, dettaglio, c.Adesso));
        else esistente.AggiornaCalcolo(regola.Id, calcolato, v.Valuta, motivo, dettaglio, c.Adesso);
    }

    /// <summary>
    /// Importi riga per riga. La riga della regola si cerca così: variante di una riga a fatturazione automatica, variante
    /// esatta, prodotto. Percentuale = totale di riga × valore / 100; fisso = valore × mesi di fatturazione / 12 × quantità.
    /// Le righe di rinnovo si saltano se la regola non vale per i rinnovi; per la rete si saltano anche quelle a zero.
    /// </summary>
    internal static (decimal Totale, List<RigaCalcolo> Righe) PerProdotto(Vendita v, RegolaEconomica regola, OrigineCliente origine, bool rete)
    {
        var totale = 0m;
        var righe = new List<RigaCalcolo>();
        foreach (var linea in v.Righe)
        {
            var (rigaRegola, variante) = RigaPer(regola, linea.ProdottoId, linea.VarianteId);
            if (rigaRegola is null) continue;
            var quantita = Math.Max(1, linea.Quantita);
            var mesi = variante?.Mesi;
            var fase = PeriodiCommissione.Fase(linea.ProdottoId, linea.VarianteId, mesi, v.Ricorrente, v.Periodi);
            if (fase.Fase == FaseCommissione.Rinnovo && !regola.ValeAncheRinnovi) continue;
            var i = rigaRegola.Importi;
            var lead = origine == OrigineCliente.Lead;
            var valore = (rete, fase.Fase == FaseCommissione.Rinnovo) switch
            {
                (false, false) => lead ? i.Lead : i.Diretto,
                (false, true) => lead ? i.RinnovoLead : i.RinnovoDiretto,
                (true, false) => lead ? i.ReteLead : i.ReteDiretto,
                (true, true) => lead ? i.RinnovoReteLead : i.RinnovoReteDiretto,
            };
            var importo = rigaRegola.Modo == ModoValore.Percentuale
                ? linea.Totale * valore / 100
                : (mesi is { } m ? valore * m / 12 : valore) * quantita;
            var unitario = importo / quantita;
            if (rete && unitario <= 0) continue;
            totale += importo;
            righe.Add(new RigaCalcolo(linea.ProdottoId, linea.VarianteId > 0 ? linea.VarianteId : null,
                linea.Nome.Length > 0 ? linea.Nome : rigaRegola.NomeProdotto, quantita, Math.Round(unitario, 2, MidpointRounding.AwayFromZero),
                rigaRegola.Modo, valore, fase.Fase, fase.Fonte, fase.InizioIl, fase.PeriodoIl, variante?.Etichetta, mesi));
        }
        return (totale, righe);
    }

    private static (RigaProdotto? Riga, VarianteFatturazione? Variante) RigaPer(RegolaEconomica regola, int prodottoId, int varianteId)
    {
        if (varianteId > 0)
        {
            foreach (var r in regola.Righe.Where(r => r.ProdottoId == prodottoId && r.Fatturazione == Fatturazione.Automatica))
                if (r.VariantiFatturazione.FirstOrDefault(x => x.VarianteId == varianteId) is { } variante) return (r, variante);
            if (regola.Righe.FirstOrDefault(r => r.ProdottoId == prodottoId && r.VarianteId == varianteId) is { } esatta) return (esatta, null);
        }
        return (regola.Righe.FirstOrDefault(r => r.ProdottoId == prodottoId && r.VarianteId is null && r.Fatturazione != Fatturazione.Automatica), null);
    }

    /// <summary>Il contratto firmato e attivo, o scaduto, che copre la data di competenza; con più contratti il più recente.</summary>
    private static Contratto? ContrattoValido(ContestoCalcolo c, Guid collaboratoreId)
    {
        var data = c.Vendita.DataCompetenza;
        return c.Contratti[collaboratoreId].Where(k => k.ValeAl(data)).OrderByDescending(k => k.DecorrenzaIl).FirstOrDefault();
    }

    /// <summary>Lead se lo dice l'attribuzione manuale o il tipo del coupon (A7), altrimenti cliente diretto.</summary>
    private static OrigineCliente Origine(ContestoCalcolo c) =>
        c.Vendita.AttribuzioneManuale?.Origine
        ?? (c.Coupon?.Tipo == TipoCoupon.Segnalazione ? OrigineCliente.Lead : OrigineCliente.Diretto);

    private static string Prefisso(Vendita v) => $"{(v.Piattaforma == Piattaforma.WooCommerce ? "woocommerce" : "stripe")}:{v.IdEsterno}";
}
