using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;

namespace CP.Tests.Domain;

/// <summary>
/// Il motore delle commissioni: regole del vecchio portale (casi di <c>tests/*.test.ts</c> e di <c>sales.ts</c>) e le
/// correzioni decise il 27/11/2026, con gli stessi esempi numerici del piano (paragrafo 5).
/// </summary>
public sealed class MotoreCommissioniTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime DataOrdine = new(2026, 3, 15, 9, 0, 0, DateTimeKind.Utc);

    private sealed class Scenario
    {
        public Collaboratore Mario { get; } = Persona("Mario Rossi");
        public Collaboratore Luca { get; } = Persona("Luca Bianchi");
        public Collaboratore Anna { get; } = Persona("Anna Verdi");
        public List<Contratto> Contratti { get; } = [];
        public Dictionary<Guid, RegolaEconomica> Regole { get; } = [];
        public List<Commissione> Commissioni { get; } = [];
        public List<Commissione> Rettifiche { get; } = [];
        public Coupon? Coupon { get; set; }

        public Scenario() => Luca.ImpostaSuperiore(null, new Dictionary<Guid, Guid?>(), Adesso);

        public RegolaEconomica Regola(DatiRegola dati)
        {
            var r = new RegolaEconomica(dati, Adesso);
            Regole[r.Id] = r;
            return r;
        }

        public Contratto Contratto(Collaboratore c, RegolaEconomica r, DateTime? decorrenza = null, DateTime? scadenza = null,
            StatoContratto stato = StatoContratto.FirmatoAttivo)
        {
            var k = new Contratto(c.Id, new DatiContratto($"C-{Contratti.Count + 1}", "Partnership", stato, r.Id,
                decorrenza ?? new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), scadenza, false, false, null, ModalitaRinnovo.Manuale, 0, null), Adesso);
            Contratti.Add(k);
            return k;
        }

        public ContestoCalcolo Contesto(Vendita v)
        {
            var c = new ContestoCalcolo
            {
                Vendita = v, Coupon = Coupon,
                Collaboratori = new[] { Mario, Luca, Anna }.ToDictionary(x => x.Id, x => new InfoCollaboratore(x.Nome, x.SuperioreId)),
                Contratti = Contratti.ToLookup(x => x.CollaboratoreId), Regole = Regole, Commissioni = Commissioni, Rettifiche = Rettifiche, Adesso = Adesso,
            };
            return c;
        }

        /// <summary>Calcola e "salva": le nuove commissioni entrano tra quelle della vendita, le rettifiche a parte.</summary>
        public void Calcola(Vendita v) => Salva(Contesto(v), MotoreCommissioni.Calcola);

        public void Salva(ContestoCalcolo c, Action<ContestoCalcolo> azione)
        {
            azione(c);
            Commissioni.AddRange(c.Nuove.Where(n => n.Tipo != TipoCommissione.Rettifica));
            Rettifiche.AddRange(c.Nuove.Where(n => n.Tipo == TipoCommissione.Rettifica));
        }

        public Commissione Di(Collaboratore c) => Commissioni.Single(k => k.BeneficiarioId == c.Id);
    }

    private static Collaboratore Persona(string nome) =>
        new(nome, $"{nome.Replace(" ", ".").ToLowerInvariant()}@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, Adesso);

    private static DatiRegola Fissa(decimal importo, bool rinnovi = false, decimal? rinnovo = null) =>
        new("Fissa", TipoCalcolo.Fisso, importo, rinnovi, rinnovo, [], false, true);

    private static DatiRegola Percentuale(decimal valore) => new("Percentuale", TipoCalcolo.Percentuale, valore, false, null, [], false, true);

    private static RigaProdotto Riga(int prodotto, decimal diretto, decimal lead = 0, decimal reteDiretto = 0, decimal reteLead = 0,
        ModoValore modo = ModoValore.Fisso, int? variante = null, decimal? rinnovoDiretto = null) =>
        new(prodotto, variante, $"Prodotto {prodotto}", null, modo, Fatturazione.Manuale, [],
            new ImportiRiga(diretto, lead, rinnovoDiretto ?? diretto, lead, reteDiretto, reteLead, reteDiretto, reteLead));

    private static DatiRegola PerProdotto(bool rinnovi, params RigaProdotto[] righe) =>
        new("Per prodotto", TipoCalcolo.PerProdotto, null, rinnovi, null, righe, false, true);

    private static Vendita Woo(Collaboratore collaboratore, Coupon? coupon, string stato = "processing", decimal totale = 115.90m,
        decimal baseRighe = 90m, bool ricorrente = false, IReadOnlyList<RigaVendita>? righe = null, IReadOnlyList<PeriodoCommissione>? periodi = null,
        AttribuzioneManuale? manuale = null) =>
        new(new DatiVendita(Piattaforma.WooCommerce, "1001", collaboratore.Id, coupon?.Id, "cliente@test.it", "Cliente", totale + 10, totale, baseRighe,
            "EUR", stato, ricorrente, DataOrdine, DataOrdine, righe ?? [new RigaVendita(10, 0, "Prodotto 10", 1, baseRighe)], periodi ?? [], [], manuale), Adesso);

    private static Vendita Stripe(Collaboratore collaboratore, Coupon coupon, decimal baseImponibile = 100m, string stato = "paid") =>
        new(new DatiVendita(Piattaforma.Stripe, "cs_1", collaboratore.Id, coupon.Id, null, null, 111.11m, 122m, baseImponibile, "EUR", stato, false,
            DataOrdine, DataOrdine, [], [], [], null, PagamentoStripe: "pi_1"), Adesso);

    private static Coupon CouponDi(Collaboratore proprietario, TipoCoupon tipo = TipoCoupon.Cliente, IReadOnlyList<Guid>? associati = null,
        BeneficiariCoupon beneficiari = BeneficiariCoupon.TuttiGliAssociati, IReadOnlyList<Guid>? scelti = null) =>
        new(CouponTests.Dati(codice: tipo == TipoCoupon.Segnalazione ? "ROSSILEAD" : "ROSSI10", tipo: tipo, associati: associati,
            beneficiari: beneficiari, scelti: scelti), proprietario, Adesso);

    [Fact]
    public void A3_la_percentuale_si_calcola_sul_totale_di_riga_senza_IVA_e_spedizione()
    {
        // Prodotto da 100 € con coupon del 10 % (riga 90,00 €), IVA e spedizione: totale ordine 115,90 €.
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Percentuale(10)));
        s.Calcola(Woo(s.Mario, s.Coupon));
        Assert.Equal(9.00m, s.Di(s.Mario).Importo);

        var p = new Scenario();
        p.Coupon = CouponDi(p.Mario);
        p.Contratto(p.Mario, p.Regola(PerProdotto(false, Riga(10, 10, modo: ModoValore.Percentuale))));
        p.Calcola(Woo(p.Mario, p.Coupon));
        Assert.Equal(9.00m, p.Di(p.Mario).Importo);

        var f = new Scenario();
        f.Coupon = CouponDi(f.Mario);
        f.Contratto(f.Mario, f.Regola(Fissa(15)));
        f.Calcola(Woo(f.Mario, f.Coupon));
        Assert.Equal(15.00m, f.Di(f.Mario).Importo);
        Assert.Equal(StatoCommissione.InAttesa, f.Di(f.Mario).Stato);
        Assert.Equal(TipoCommissione.Diretta, f.Di(f.Mario).Tipo);
    }

    [Fact]
    public void La_rete_segue_i_superiori_con_gli_importi_di_rete_e_il_lead_viene_dal_tipo_del_coupon()
    {
        var s = new Scenario();
        s.Mario.ImpostaSuperiore(s.Luca.Id, new Dictionary<Guid, Guid?> { [s.Mario.Id] = null, [s.Luca.Id] = null, [s.Anna.Id] = null }, Adesso);
        s.Coupon = CouponDi(s.Mario, TipoCoupon.Segnalazione);
        s.Contratto(s.Mario, s.Regola(PerProdotto(false, Riga(10, diretto: 30, lead: 40, reteDiretto: 5, reteLead: 7))));
        s.Contratto(s.Luca, s.Regola(PerProdotto(false, Riga(10, diretto: 50, lead: 60, reteDiretto: 8, reteLead: 12))));
        s.Calcola(Woo(s.Mario, s.Coupon));

        Assert.Equal(40m, s.Di(s.Mario).Importo); // lead: importo "Lead" della riga di Mario
        var rete = s.Di(s.Luca);
        Assert.Equal(12m, rete.Importo); // retrocessione di rete lead del contratto di Luca
        Assert.Equal(TipoCommissione.Rete, rete.Tipo);
        Assert.Equal("Retrocessione rete da Mario Rossi.", rete.Motivo);
        Assert.Equal(OrigineCliente.Lead, rete.Dettaglio!.Origine);
    }

    [Fact]
    public void La_rete_vale_solo_con_regole_per_prodotto()
    {
        var s = new Scenario();
        s.Mario.ImpostaSuperiore(s.Luca.Id, new Dictionary<Guid, Guid?> { [s.Mario.Id] = null, [s.Luca.Id] = null }, Adesso);
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Fissa(20)));
        s.Contratto(s.Luca, s.Regola(Fissa(10)));
        s.Calcola(Woo(s.Mario, s.Coupon));
        Assert.Single(s.Commissioni);
    }

    [Fact]
    public void Con_i_beneficiari_scelti_il_principale_puo_restare_senza_diretta()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario, associati: [s.Anna.Id], beneficiari: BeneficiariCoupon.Scelti, scelti: [s.Anna.Id]);
        s.Contratto(s.Mario, s.Regola(PerProdotto(false, Riga(10, 30, reteDiretto: 5))));
        s.Contratto(s.Anna, s.Regola(PerProdotto(false, Riga(10, 25, reteDiretto: 6))));
        s.Calcola(Woo(s.Mario, s.Coupon));

        var sola = Assert.Single(s.Commissioni);
        Assert.Equal((s.Anna.Id, 6m, TipoCommissione.Rete), (sola.BeneficiarioId, sola.Importo, sola.Tipo));
    }

    [Fact]
    public void Contratto_scaduto_vale_per_le_vendite_del_suo_periodo_e_senza_contratto_si_annulla()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        var regola = s.Regola(Fissa(15));
        s.Contratto(s.Mario, regola, scadenza: new DateTime(2026, 6, 30, 0, 0, 0, DateTimeKind.Utc), stato: StatoContratto.Scaduto);
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);
        Assert.Equal(15m, s.Di(s.Mario).Importo);

        // B1: disattivare la regola annulla le commissioni in attesa.
        regola.Disattiva(Adesso);
        s.Calcola(v);
        Assert.Equal(StatoCommissione.Annullata, s.Di(s.Mario).Stato);
        Assert.Equal(MotoreCommissioni.MotivoRegolaNonAttiva, s.Di(s.Mario).Motivo);

        s.Contratti.Clear();
        s.Calcola(v);
        Assert.Equal(MotoreCommissioni.MotivoNessunContratto, s.Di(s.Mario).Motivo); // già annullata: si aggiorna solo il motivo
    }

    [Fact]
    public void Una_regola_che_non_vale_per_i_rinnovi_annulla_la_commissione_di_un_rinnovo()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Fissa(15)));
        s.Calcola(Woo(s.Mario, s.Coupon, ricorrente: true));
        Assert.Empty(s.Commissioni);

        var r = new Scenario();
        r.Coupon = CouponDi(r.Mario);
        r.Contratto(r.Mario, r.Regola(Fissa(15, rinnovi: true, rinnovo: 9)));
        r.Calcola(Woo(r.Mario, r.Coupon, ricorrente: true));
        Assert.Equal(9m, r.Di(r.Mario).Importo);
        Assert.Equal(FaseCommissione.Rinnovo, r.Di(r.Mario).Dettaglio!.Fase);
    }

    [Fact]
    public void Le_rate_del_primo_anno_hanno_gli_importi_iniziali_e_la_fatturazione_automatica_li_riporta_ai_mesi()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        var automatica = new RigaProdotto(10, null, "Contabilità", null, ModoValore.Fisso, Fatturazione.Automatica,
            [new VarianteFatturazione(11, "Mensile", 1), new VarianteFatturazione(12, "Annuale", 12)],
            new ImportiRiga(120, 120, 60, 60, 0, 0, 0, 0));
        s.Contratto(s.Mario, s.Regola(new DatiRegola("Automatica", TipoCalcolo.PerProdotto, null, true, null, [automatica], false, true)));

        PeriodoCommissione Periodo(string periodo) => new(10, 11, 1, "2025-03-05T14:43:18Z", periodo);
        // 11ª rata mensile: ancora prima annualità, 120 × 1 / 12 = 10 €.
        var undicesima = Woo(s.Mario, s.Coupon, ricorrente: true, righe: [new RigaVendita(10, 11, "Contabilità mensile", 1, 50)],
            periodi: [Periodo("2026-01-05T14:43:18Z")]);
        s.Calcola(undicesima);
        Assert.Equal(10m, s.Di(s.Mario).Importo);
        Assert.Equal(FaseCommissione.Iniziale, s.Di(s.Mario).Dettaglio!.Fase);

        // 13ª rata: rinnovo, 60 × 1 / 12 = 5 €.
        var t = new Scenario { Coupon = null };
        t.Coupon = CouponDi(t.Mario);
        t.Contratto(t.Mario, t.Regola(new DatiRegola("Automatica", TipoCalcolo.PerProdotto, null, true, null, [automatica], false, true)));
        t.Calcola(Woo(t.Mario, t.Coupon, ricorrente: true, righe: [new RigaVendita(10, 11, "Contabilità mensile", 1, 50)],
            periodi: [Periodo("2026-03-05T14:43:18Z")]));
        Assert.Equal(5m, t.Di(t.Mario).Importo);

        // Rata mensile ricorrente senza decorrenza: non si indovina.
        var u = new Scenario();
        u.Coupon = CouponDi(u.Mario);
        u.Contratto(u.Mario, u.Regola(new DatiRegola("Automatica", TipoCalcolo.PerProdotto, null, true, null, [automatica], false, true)));
        var ex = Assert.Throws<DomainException>(() => u.Calcola(Woo(u.Mario, u.Coupon, ricorrente: true,
            righe: [new RigaVendita(10, 11, "Contabilità mensile", 1, 50)])));
        Assert.Contains("Decorrenza mancante", ex.Message);
    }

    [Fact]
    public void A2_un_ordine_in_sospeso_sospende_le_commissioni_che_riprendono_senza_riapprovare()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Fissa(10)));
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);
        s.Di(s.Mario).Approva(Adesso);

        v.Aggiorna(Dati(v, "on-hold"), Adesso);
        s.Calcola(v);
        var k = s.Di(s.Mario);
        Assert.True(k.Sospesa);
        Assert.Equal(StatoCommissione.DaPagare, k.Stato);
        Assert.Throws<DomainException>(() => k.SegnaPagata(Adesso, "BONIFICO-1", null, Adesso));

        v.Aggiorna(Dati(v, "processing"), Adesso);
        s.Calcola(v);
        Assert.False(k.Sospesa);
        Assert.Equal(StatoCommissione.DaPagare, k.Stato);
        Assert.Equal(10m, k.Importo);

        v.Aggiorna(Dati(v, "cancelled"), Adesso);
        s.Calcola(v);
        Assert.Equal(StatoCommissione.Annullata, k.Stato);
    }

    private static DatiVendita Dati(Vendita v, string stato) => new(v.Piattaforma, v.IdEsterno, v.CollaboratoreId, v.CouponId, v.EmailCliente,
        v.NomeCliente, v.Lordo, v.Totale, v.Base, v.Valuta, stato, v.Ricorrente, v.PagataIl, v.CreataIl, v.Righe, v.Periodi, v.Attribuzioni,
        v.AttribuzioneManuale, v.AbbonamentoStripe, v.PagamentoStripe);

    [Fact]
    public void Un_ordine_rimborsato_annulla_le_commissioni_non_pagate_e_rettifica_una_sola_volta_le_pagate()
    {
        var s = new Scenario();
        s.Mario.ImpostaSuperiore(s.Luca.Id, new Dictionary<Guid, Guid?> { [s.Mario.Id] = null, [s.Luca.Id] = null }, Adesso);
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(PerProdotto(false, Riga(10, 30, reteDiretto: 5))));
        s.Contratto(s.Luca, s.Regola(PerProdotto(false, Riga(10, 50, reteDiretto: 8))));
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);
        var pagata = s.Di(s.Mario);
        pagata.Approva(Adesso);
        pagata.SegnaPagata(Adesso, "BONIFICO-1", null, Adesso);

        v.Aggiorna(Dati(v, "refunded"), Adesso);
        s.Calcola(v);
        s.Calcola(v);
        Assert.Equal(StatoCommissione.Annullata, s.Di(s.Luca).Stato);
        Assert.Equal(StatoCommissione.Pagata, pagata.Stato);
        var rettifica = Assert.Single(s.Rettifiche);
        Assert.Equal(-30m, rettifica.Importo);
        Assert.Equal(pagata.Id, rettifica.StornoDiId);
        Assert.Equal($"woocommerce:1001:refunded:{s.Mario.Id}", rettifica.RiferimentoStorno);
        Assert.True(rettifica.Manuale);
    }

    [Fact]
    public void A1_il_rimborso_Stripe_resta_anche_dopo_la_sincronizzazione()
    {
        // Base 100 €, regola 10 %: 10 €; rimborso di 30 € → 7 € da riesaminare, anche dopo una nuova sincronizzazione.
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Percentuale(10)));
        var v = Stripe(s.Mario, s.Coupon);
        s.Calcola(v);
        Assert.Equal(10m, s.Di(s.Mario).Importo);

        var (cumulata, nuova) = v.RegistraRimborso(10000, 3000, Adesso);
        s.Salva(s.Contesto(v), c => MotoreCommissioni.Rimborso(c, cumulata, nuova, "evt_1"));
        Assert.Equal((7m, StatoCommissione.InAttesa), (s.Di(s.Mario).Importo, s.Di(s.Mario).Stato));
        Assert.StartsWith("Da riesaminare", s.Di(s.Mario).Motivo);

        v.Aggiorna(Dati(v, "paid"), Adesso); // la sincronizzazione rilegge il pagamento: ancora "paid"
        s.Calcola(v);
        Assert.Equal(7m, s.Di(s.Mario).Importo);

        (cumulata, nuova) = v.RegistraRimborso(10000, 10000, Adesso);
        s.Salva(s.Contesto(v), c => MotoreCommissioni.Rimborso(c, cumulata, nuova, "evt_2"));
        Assert.Equal(StatoCommissione.Annullata, s.Di(s.Mario).Stato);
        s.Calcola(v);
        Assert.Equal(StatoCommissione.Annullata, s.Di(s.Mario).Stato);
    }

    [Fact]
    public void A1_una_commissione_pagata_e_poi_rimborsata_in_parte_si_rettifica_una_volta_per_evento()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Percentuale(10)));
        var v = Stripe(s.Mario, s.Coupon);
        s.Calcola(v);
        s.Di(s.Mario).Approva(Adesso);
        s.Di(s.Mario).SegnaPagata(Adesso, "BONIFICO-1", null, Adesso);

        var (cumulata, nuova) = v.RegistraRimborso(10000, 3000, Adesso);
        s.Salva(s.Contesto(v), c => MotoreCommissioni.Rimborso(c, cumulata, nuova, "evt_1"));
        (cumulata, nuova) = v.RegistraRimborso(10000, 3000, Adesso); // lo stesso evento ripetuto
        s.Salva(s.Contesto(v), c => MotoreCommissioni.Rimborso(c, cumulata, nuova, "evt_1"));

        Assert.Equal(-3m, Assert.Single(s.Rettifiche).Importo);
        Assert.Equal(10m, s.Di(s.Mario).Importo);
    }

    [Fact]
    public void Le_commissioni_manuali_e_quelle_di_rete_corrette_a_mano_non_si_ricalcolano()
    {
        var s = new Scenario();
        s.Mario.ImpostaSuperiore(s.Luca.Id, new Dictionary<Guid, Guid?> { [s.Mario.Id] = null, [s.Luca.Id] = null }, Adesso);
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(PerProdotto(false, Riga(10, 30, reteDiretto: 5))));
        s.Contratto(s.Luca, s.Regola(PerProdotto(false, Riga(10, 50, reteDiretto: 20))));
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);
        var rete = s.Di(s.Luca);
        rete.ModificaManuale(new DatiCommissioneManuale(s.Luca.Id, v.Id, rete.RegolaEconomicaId, 25, "EUR", StatoCommissione.InAttesa,
            "Corretta a mano", null, null, null), Adesso);

        rete.AnnullaPerRicalcolo(Adesso); // A4: il ricalcolo della rete non tocca le manuali
        s.Calcola(v);
        Assert.Equal((25m, StatoCommissione.InAttesa, true), (rete.Importo, rete.Stato, rete.Manuale));
    }

    [Fact]
    public void Riattribuire_la_vendita_annulla_le_commissioni_del_collaboratore_precedente()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        s.Contratto(s.Mario, s.Regola(Fissa(10)));
        s.Contratto(s.Anna, s.Regola(Fissa(12)));
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);

        v.AssegnaCollaboratore(s.Anna.Id, Adesso);
        s.Coupon = CouponDi(s.Anna);
        s.Salva(s.Contesto(v), c => MotoreCommissioni.Riattribuisci(c, s.Mario.Id));
        s.Calcola(v);
        Assert.Equal(StatoCommissione.Annullata, s.Di(s.Mario).Stato);
        Assert.Equal(12m, s.Di(s.Anna).Importo);
    }

    [Fact]
    public void Con_l_attribuzione_manuale_la_rete_e_quella_scelta_senza_gerarchia()
    {
        var s = new Scenario();
        s.Mario.ImpostaSuperiore(s.Luca.Id, new Dictionary<Guid, Guid?> { [s.Mario.Id] = null, [s.Luca.Id] = null }, Adesso);
        s.Contratto(s.Mario, s.Regola(PerProdotto(false, Riga(10, 30, lead: 35, reteDiretto: 5, reteLead: 6))));
        s.Contratto(s.Luca, s.Regola(PerProdotto(false, Riga(10, 50, reteDiretto: 8, reteLead: 9))));
        s.Contratto(s.Anna, s.Regola(PerProdotto(false, Riga(10, 40, reteDiretto: 7, reteLead: 4))));
        var manuale = AttribuzioneManuale.Crea(s.Mario.Id, [s.Anna.Id, s.Mario.Id, s.Anna.Id], OrigineCliente.Lead);
        Assert.Equal([s.Anna.Id], manuale.Rete);
        s.Calcola(Woo(s.Mario, null, manuale: manuale));

        Assert.Equal(35m, s.Di(s.Mario).Importo);
        Assert.Equal(4m, s.Di(s.Anna).Importo);
        Assert.DoesNotContain(s.Commissioni, k => k.BeneficiarioId == s.Luca.Id);
    }

    [Fact]
    public void Una_commissione_approvata_o_pagata_non_cambia_se_cambia_la_regola()
    {
        var s = new Scenario();
        s.Coupon = CouponDi(s.Mario);
        var regola = s.Regola(Fissa(10));
        s.Contratto(s.Mario, regola);
        var v = Woo(s.Mario, s.Coupon);
        s.Calcola(v);
        s.Di(s.Mario).Approva(Adesso);
        regola.Aggiorna(Fissa(99), Adesso);
        s.Calcola(v);
        Assert.Equal((10m, StatoCommissione.DaPagare), (s.Di(s.Mario).Importo, s.Di(s.Mario).Stato));
    }

    // Casi di tests/commission-period.test.ts e subscription-attribution.test.ts del vecchio portale.

    private static FaseCommissione Fase(int mesi, string periodo, string inizio = "2025-01-01T00:00:00Z") =>
        PeriodiCommissione.Fase(10, 11, mesi, true, [new PeriodoCommissione(10, 11, mesi, inizio, periodo)]).Fase;

    [Fact]
    public void Tutte_le_rate_mensili_e_trimestrali_del_primo_anno_sono_iniziali()
    {
        for (var mese = 1; mese <= 12; mese++) Assert.Equal(FaseCommissione.Iniziale, Fase(1, $"2025-{mese:00}-01T00:00:00Z"));
        foreach (var mese in new[] { 1, 4, 7, 10 }) Assert.Equal(FaseCommissione.Iniziale, Fase(3, $"2025-{mese:00}-01T00:00:00Z"));
        foreach (var mesi in new[] { 1, 3, 12 }) Assert.Equal(FaseCommissione.Rinnovo, Fase(mesi, "2026-01-01T00:00:00Z"));
        Assert.Equal(FaseCommissione.Iniziale, Fase(1, "2025-02-27T23:59:59Z", "2024-02-29T00:00:00Z"));
        Assert.Equal(FaseCommissione.Rinnovo, Fase(1, "2025-02-28T00:00:00Z", "2024-02-29T00:00:00Z"));
        Assert.Equal(FaseCommissione.Mista, PeriodiCommissione.Complessiva([FaseCommissione.Iniziale, FaseCommissione.Rinnovo]));
    }

    [Fact]
    public void Senza_decorrenza_valida_non_si_tira_a_indovinare()
    {
        foreach (var mesi in new[] { 1m, 3m })
            Assert.Contains("Decorrenza mancante", Assert.Throws<DomainException>(() => PeriodiCommissione.Fase(10, 11, mesi, true, [])).Message);
        Assert.Equal(FaseCommissione.Rinnovo, PeriodiCommissione.Fase(10, 11, 12, true, []).Fase);
        Assert.Contains("non valido", Assert.Throws<DomainException>(() => Fase(1, "2024-01-01T00:00:00Z")).Message);
        Assert.Contains("non valido", Assert.Throws<DomainException>(() => Fase(1, "2025-02-31T00:00:00Z")).Message);
        var doppio = new PeriodoCommissione(10, 11, 1, "2025-01-01T00:00:00Z", "2025-02-01T00:00:00Z");
        Assert.Contains("ambigua", Assert.Throws<DomainException>(() => PeriodiCommissione.Fase(10, 11, 1, true, [doppio, doppio])).Message);
    }

    [Fact]
    public void Un_webhook_successivo_non_cancella_una_decorrenza_gia_nota()
    {
        var periodo = new PeriodoCommissione(1, 2, 3, "2026-01-01T00:00:00Z", "2026-04-01T00:00:00Z");
        RigaVendita[] righe = [new RigaVendita(1, 2, "X", 1, 10)];
        Assert.Equal([periodo], Vendita.ConservaPeriodiNoti([periodo with { PeriodoIl = "" }], righe, [periodo]));
        Assert.Equal([periodo], Vendita.ConservaPeriodiNoti([], righe, [periodo]));
        Assert.Empty(Vendita.ConservaPeriodiNoti([], [], [periodo]));
        var cambiato = periodo with { InizioIl = "2026-02-01T00:00:00Z", PeriodoIl = "" };
        Assert.Equal([cambiato], Vendita.ConservaPeriodiNoti([cambiato], righe, [periodo]));
    }

    // Casi di tests/monthly-payments.test.ts.

    [Fact]
    public void Dal_giorno_10_ora_italiana_si_pagano_i_mesi_precedenti()
    {
        DateTime U(string s) => DateTime.Parse(s, null, System.Globalization.DateTimeStyles.AdjustToUniversal);
        Assert.Equal("2026-09", PagamentiMensili.Finestra(U("2026-10-09T21:59:59Z")).Mese);
        Assert.Equal("2026-10", PagamentiMensili.Finestra(U("2026-10-09T22:00:00Z")).Mese);
        Assert.True(PagamentiMensili.PrimaDelMese(U("2026-09-30T21:59:59Z"), "2026-10"));
        Assert.False(PagamentiMensili.PrimaDelMese(U("2026-09-30T22:00:00Z"), "2026-10"));

        var finestra = PagamentiMensili.Finestra(U("2026-10-22T10:00:00Z"));
        Assert.Equal("2026-10-10", finestra.Scadenza);
        Assert.True(PagamentiMensili.PrimaDelMese(U("2026-08-12T10:00:00Z"), finestra.Mese));
        Assert.False(PagamentiMensili.PrimaDelMese(U("2026-10-01T10:00:00Z"), finestra.Mese));

        Assert.Equal("2026-12", PagamentiMensili.Finestra(U("2027-01-09T22:59:59Z")).Mese);
        Assert.Equal("2027-01", PagamentiMensili.Finestra(U("2027-01-09T23:00:00Z")).Mese);
        Assert.True(PagamentiMensili.PrimaDelMese(U("2026-12-31T22:59:59Z"), "2027-01"));
        Assert.False(PagamentiMensili.PrimaDelMese(U("2026-12-31T23:00:00Z"), "2027-01"));
    }
}
