using CP.Domain.Catalogo;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;

namespace CP.Tests.Domain;

public sealed class CollaboratoriTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);

    private static Collaboratore Nuovo(string nome) =>
        new(nome, $"{nome.ToLowerInvariant()}@test.it", TipoCollaboratore.Partner, Collaboratore.SezioniPredefinite, null, Adesso);

    [Fact]
    public void La_gerarchia_non_ammette_cicli_neanche_indiretti()
    {
        var a = Nuovo("Anna");
        var b = Nuovo("Bruno");
        var c = Nuovo("Carla");
        b.ImpostaSuperiore(a.Id, new Dictionary<Guid, Guid?> { [a.Id] = null, [b.Id] = null, [c.Id] = null }, Adesso);
        c.ImpostaSuperiore(b.Id, new Dictionary<Guid, Guid?> { [a.Id] = null, [b.Id] = a.Id, [c.Id] = null }, Adesso);

        var gerarchia = new Dictionary<Guid, Guid?> { [a.Id] = null, [b.Id] = a.Id, [c.Id] = b.Id };
        var ex = Assert.Throws<DomainException>(() => a.ImpostaSuperiore(c.Id, gerarchia, Adesso));
        Assert.Contains("ciclo", ex.Message);
        Assert.Throws<DomainException>(() => a.ImpostaSuperiore(a.Id, gerarchia, Adesso));
    }

    [Fact]
    public void Sé_stesso_e_i_subordinati_non_sono_superiori_possibili()
    {
        var a = Guid.NewGuid(); var b = Guid.NewGuid(); var c = Guid.NewGuid(); var d = Guid.NewGuid();
        var esclusi = Collaboratore.ConSubordinati(a, [(a, null), (b, a), (c, b), (d, null)]);
        Assert.Equal(new[] { a, b, c }.Order(), esclusi.Order());
    }

    [Theory]
    [InlineData("non-una-email")]
    [InlineData("due@@test.it")]
    [InlineData("senza@punto")]
    public void Email_non_valide_sono_rifiutate(string email) =>
        Assert.Throws<DomainException>(() => new Collaboratore("X", email, TipoCollaboratore.Partner, [SezionePortale.Cruscotto], null, Adesso));

    [Fact]
    public void Email_in_minuscolo_e_slug_controllato()
    {
        var c = new Collaboratore("Mario", " Mario.Rossi@Test.IT ", TipoCollaboratore.Affiliato, [SezionePortale.Lead], "Mario-Rossi", Adesso);
        Assert.Equal("mario.rossi@test.it", c.Email);
        Assert.Equal("mario-rossi", c.SlugTracciamento);
        Assert.Throws<DomainException>(() => c.Aggiorna("Mario", c.Email, c.Tipo, c.Sezioni, "mario rossi", Adesso));
    }

    [Fact]
    public void Serve_almeno_una_sezione_del_portale() =>
        Assert.Throws<DomainException>(() => new Collaboratore("X", "x@test.it", TipoCollaboratore.Partner, [], null, Adesso));

    [Fact]
    public void Le_sezioni_vuote_del_vecchio_portale_diventano_tutte()
    {
        Assert.Equal(Enum.GetValues<SezionePortale>(), NomiCollaboratori.SezioniDaVecchioPortale([]));
        Assert.Equal([SezionePortale.Lead, SezionePortale.Rete], NomiCollaboratori.SezioniDaVecchioPortale(["network", "leads", "sconosciuta"]));
    }
}

public sealed class RegoleEconomicheTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
    private static readonly ImportiRiga Importi = new(10, 20, 5, 8, 2, 3, 1, 1);

    private static RigaProdotto Riga(int prodotto, int? variante = null, ModoValore modo = ModoValore.Fisso, ImportiRiga? importi = null) =>
        new(prodotto, variante, $"Prodotto {prodotto}", null, modo, Fatturazione.Manuale, [], importi ?? Importi);

    private static DatiRegola PerProdotto(bool rinnovi, params RigaProdotto[] righe) =>
        new("Regola", TipoCalcolo.PerProdotto, null, rinnovi, null, righe, false, true);

    [Fact]
    public void Lo_stesso_prodotto_non_puo_comparire_in_due_righe()
    {
        Assert.Throws<DomainException>(() => new RegolaEconomica(PerProdotto(true, Riga(1), Riga(1)), Adesso));
        // Varianti diverse dello stesso prodotto vanno bene.
        _ = new RegolaEconomica(PerProdotto(true, Riga(1, 11), Riga(1, 12)), Adesso);
    }

    [Fact]
    public void Una_riga_automatica_occupa_tutte_le_sue_varianti_di_fatturazione()
    {
        var automatica = new RigaProdotto(1, null, "Regime forfettario", null, ModoValore.Fisso, Fatturazione.Automatica,
            [new(11, "Mensile", 1), new(12, "Annuale", 12)], Importi);
        Assert.Throws<DomainException>(() => new RegolaEconomica(PerProdotto(true, automatica, Riga(1, 12)), Adesso));
    }

    [Fact]
    public void Le_percentuali_non_superano_il_cento()
    {
        Assert.Throws<DomainException>(() => Riga(1, modo: ModoValore.Percentuale, importi: Importi with { Lead = 101 }));
        Assert.Throws<DomainException>(() => new RegolaEconomica(new("P", TipoCalcolo.Percentuale, 120, false, null, [], false, true), Adesso));
    }

    [Fact]
    public void Senza_rinnovi_gli_importi_dei_rinnovi_ricopiano_la_prima_vendita()
    {
        var regola = new RegolaEconomica(PerProdotto(false, Riga(1)), Adesso);
        var i = regola.Righe.Single().Importi;
        Assert.Equal((10m, 20m, 2m, 3m), (i.RinnovoDiretto, i.RinnovoLead, i.RinnovoReteDiretto, i.RinnovoReteLead));
    }

    [Fact]
    public void Una_regola_fissa_con_i_rinnovi_vuole_il_valore_sui_rinnovi()
    {
        Assert.Throws<DomainException>(() => new RegolaEconomica(new("F", TipoCalcolo.Fisso, 50, true, null, [], false, true), Adesso));
        var r = new RegolaEconomica(new("F", TipoCalcolo.Fisso, 50, true, 25, [], false, true), Adesso);
        Assert.Equal((50m, 25m), (r.Importo, r.ValoreRinnovo));
    }

    [Fact]
    public void Una_regola_predefinita_e_sempre_attiva()
    {
        var r = new RegolaEconomica(new("D", TipoCalcolo.Percentuale, 10, false, null, [], Predefinita: true, Attiva: false), Adesso);
        Assert.True(r.Attiva);
        r.Disattiva(Adesso);
        Assert.False(r.Predefinita);
    }

    [Fact]
    public void Il_nome_unico_ignora_le_maiuscole_ma_non_gli_accenti()
    {
        Assert.True(RegolaEconomica.StessoNome("Partner Standard", "partner standard "));
        Assert.False(RegolaEconomica.StessoNome("Qualità", "Qualita"));
    }
}

public sealed class ContrattiTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
    private static DateTime Utc(int a, int m, int g) => new(a, m, g, 0, 0, 0, DateTimeKind.Utc);

    private static DatiContratto Dati(StatoContratto stato = StatoContratto.FirmatoAttivo, DateTime? decorrenza = null, DateTime? scadenza = null,
        bool tacito = false, int mesi = 12, Guid? regola = null) =>
        new("PART-2026-001", "Partnership", stato, regola ?? Guid.NewGuid(), decorrenza ?? Utc(2025, 1, 15), scadenza, tacito, tacito, mesi,
            ModalitaRinnovo.Approvazione, 60, null);

    [Theory]
    [InlineData(2026, 1, 31, 1, 2026, 2, 28)]
    [InlineData(2024, 1, 31, 1, 2024, 2, 29)]
    [InlineData(2024, 2, 29, 12, 2025, 2, 28)]
    [InlineData(2026, 3, 15, 3, 2026, 6, 15)]
    public void I_mesi_si_aggiungono_fermando_il_giorno_a_fine_mese(int a, int m, int g, int mesi, int ea, int em, int eg) =>
        Assert.Equal(Utc(ea, em, eg), Contratto.AggiungiMesi(Utc(a, m, g), mesi));

    [Fact]
    public void Il_rinnovo_tacito_aggiunge_periodi_finché_la_scadenza_supera_oggi()
    {
        var c = new Contratto(Guid.NewGuid(), Dati(scadenza: Utc(2026, 1, 15), tacito: true, mesi: 3), Utc(2025, 1, 10));
        var n = c.RinnovaTacitamente(Adesso, []);
        Assert.Equal(4, n); // 15/04, 15/07, 15/10, 15/01/2027
        Assert.Equal(Utc(2027, 1, 15), c.ScadenzaIl);
        Assert.Equal(StatoContratto.FirmatoAttivo, c.Stato);
        Assert.All(c.StoricoRinnovi, r => Assert.Equal(OrigineRinnovo.Automatico, r.Origine));
    }

    [Fact]
    public void Il_rinnovo_tacito_si_ferma_se_si_sovrapporrebbe_a_un_altro_contratto_attivo()
    {
        var collaboratore = Guid.NewGuid();
        var vecchio = new Contratto(collaboratore, Dati(scadenza: Utc(2026, 1, 15), tacito: true), Utc(2025, 1, 10));
        var nuovo = new Contratto(collaboratore, Dati(decorrenza: Utc(2026, 6, 1)) with { Numero = "PART-2026-002" }, Utc(2026, 5, 1));
        Assert.Equal(0, vecchio.RinnovaTacitamente(Adesso, [nuovo]));
        Assert.Equal(Utc(2026, 1, 15), vecchio.ScadenzaIl);
    }

    [Fact]
    public void Prorogare_a_mano_un_contratto_tacito_finisce_nello_storico()
    {
        var c = new Contratto(Guid.NewGuid(), Dati(scadenza: Utc(2026, 1, 15), tacito: true), Utc(2025, 1, 10));
        c.Aggiorna(Dati(scadenza: Utc(2026, 7, 15), tacito: true), Adesso);
        Assert.Equal(OrigineRinnovo.Manuale, Assert.Single(c.StoricoRinnovi).Origine);
    }

    [Fact]
    public void Regole_di_validita_del_contratto()
    {
        Assert.Throws<DomainException>(() => new Contratto(Guid.NewGuid(), Dati(scadenza: Utc(2024, 1, 1)), Adesso));        // scadenza prima della decorrenza
        Assert.Throws<DomainException>(() => new Contratto(Guid.NewGuid(), Dati(StatoContratto.Scaduto), Adesso));          // scaduto senza scadenza
        Assert.Throws<DomainException>(() => new Contratto(Guid.NewGuid(), Dati(tacito: true), Adesso));                    // tacito senza scadenza
        Assert.Throws<DomainException>(() => new Contratto(Guid.NewGuid(), Dati() with { Numero = "con spazi" }, Adesso));
    }

    [Fact]
    public void Attivazione_vuole_collaboratore_attivo_regola_attiva_e_nessuna_sovrapposizione()
    {
        var collaboratore = Guid.NewGuid();
        var c = new Contratto(collaboratore, Dati(), Adesso);
        Assert.Throws<DomainException>(() => c.ControllaAttivazione(false, true, []));
        Assert.Throws<DomainException>(() => c.ControllaAttivazione(true, false, []));
        var altro = new Contratto(collaboratore, Dati(decorrenza: Utc(2026, 1, 1)) with { Numero = "PART-2026-009" }, Adesso);
        Assert.Throws<DomainException>(() => c.ControllaAttivazione(true, true, [altro]));
        c.ControllaAttivazione(true, true, []);
    }

    [Fact]
    public void Un_contratto_scaduto_vale_ancora_per_le_vendite_del_suo_periodo()
    {
        var c = new Contratto(Guid.NewGuid(), Dati(StatoContratto.Scaduto, Utc(2026, 1, 1), Utc(2026, 6, 30)), Adesso);
        Assert.True(c.ValeAl(Utc(2026, 5, 15)));
        Assert.False(c.ValeAl(Utc(2026, 7, 1)));
        Assert.Equal(StatoContratto.Scaduto, new Contratto(Guid.NewGuid(), Dati(scadenza: Utc(2026, 6, 30)), Adesso).StatoEffettivo(Adesso));
    }
}

public sealed class MaterialiTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);
    private static readonly FileMateriale File = new("materiali/abc.pdf", "listino.pdf", "application/pdf", 10);

    private static Materiale Con(VisibilitaMateriale v, params Guid[] destinatari) =>
        new(new DatiMateriale("Listino", "Commerciale", null, null, v, destinatari, true), File, null, Adesso);

    [Fact]
    public void La_visibilita_segue_tipo_e_destinatari()
    {
        var mario = Guid.NewGuid();
        Assert.True(Con(VisibilitaMateriale.Tutti).VisibileA(mario, TipoCollaboratore.Influencer));
        Assert.True(Con(VisibilitaMateriale.Affiliati).VisibileA(mario, TipoCollaboratore.Affiliato));
        Assert.False(Con(VisibilitaMateriale.Affiliati).VisibileA(mario, TipoCollaboratore.Partner));
        Assert.True(Con(VisibilitaMateriale.Selezionati, mario).VisibileA(mario, TipoCollaboratore.Partner));
        Assert.False(Con(VisibilitaMateriale.Selezionati, Guid.NewGuid()).VisibileA(mario, TipoCollaboratore.Partner));
        var eliminato = Con(VisibilitaMateriale.Tutti);
        eliminato.Elimina(Adesso);
        Assert.False(eliminato.VisibileA(mario, TipoCollaboratore.Partner));
    }

    [Fact]
    public void Collaboratori_scelti_vuole_almeno_un_destinatario() =>
        Assert.Throws<DomainException>(() => Con(VisibilitaMateriale.Selezionati));

    [Fact]
    public void I_formati_si_riconoscono_dai_primi_byte()
    {
        Assert.True(FormatiMateriale.ContenutoValido(".pdf", "%PDF-1.7"u8));
        Assert.False(FormatiMateriale.ContenutoValido(".pdf", "<html>"u8));
        Assert.True(FormatiMateriale.ContenutoValido(".png", [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 0]));
        Assert.True(FormatiMateriale.ContenutoValido(".docx", [0x50, 0x4b, 0x03, 0x04, 0]));
        Assert.True(FormatiMateriale.ContenutoValido(".webp", "RIFF\0\0\0\0WEBPVP8 "u8));
        Assert.Null(FormatiMateriale.Estensione("virus.exe"));
    }

    [Fact]
    public void I_link_devono_essere_https() =>
        Assert.Throws<DomainException>(() => new Materiale(new DatiMateriale("L", "C", null, null, VisibilitaMateriale.Tutti, [], true), null, "http://esempio.it", Adesso));
}

public sealed class SegnalazioniTests
{
    [Fact]
    public void Email_in_minuscolo_partita_iva_in_maiuscolo_e_lunghezze_controllate()
    {
        var s = new Segnalazione(Guid.NewGuid(), null, new DatiSegnalazione("Anna", "Bianchi", "Anna@Test.IT", null, "Acme", "it01234567897", "Apertura partita IVA", null), DateTime.UtcNow);
        Assert.Equal(("anna@test.it", "IT01234567897"), (s.Email, s.PartitaIva));
        Assert.Throws<DomainException>(() => new Segnalazione(Guid.NewGuid(), null,
            new DatiSegnalazione("Anna", "Bianchi", "anna@test.it", new string('1', 61), null, null, "X", null), DateTime.UtcNow));
    }
}

public sealed class CatalogoTests
{
    [Theory]
    [InlineData("Regime Forfettario 2026 [annuale]", "tenuta-contabile-forfettaria")]
    [InlineData("Apertura Partita IVA", "apertura-partita-iva")]
    [InlineData("Dichiarazione dei redditi - semplificato", "dichiarazione-redditi-persone-fisiche-semplificato")]
    [InlineData("Variazione CCIAA", "modifiche-cancellazioni-camera-commercio")]
    public void I_servizi_noti_si_riconoscono_dal_nome(string prodotto, string chiave) =>
        Assert.Equal(chiave, ServiziCatalogo.Classifica(prodotto).Chiave);

    [Fact]
    public void Gli_altri_prodotti_hanno_una_categoria_di_ripiego()
    {
        var s = ServiziCatalogo.Classifica("Firma digitale remota");
        Assert.Equal(("woo-firma-digitale-remota", "Identità digitale"), (s.Chiave, s.Categoria));
        Assert.Equal("perche e cosi", ServiziCatalogo.Normalizza("Perché è così!"));
    }
}
