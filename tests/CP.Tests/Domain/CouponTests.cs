using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Coupons;
using CP.Domain.Integrazioni;

namespace CP.Tests.Domain;

/// <summary>Regole dei coupon (come il vecchio portale), import da WooCommerce/Stripe ed eventi dei webhook.</summary>
public sealed class CouponTests
{
    private static readonly DateTime Adesso = new(2026, 11, 27, 10, 0, 0, DateTimeKind.Utc);

    private static Collaboratore Collaboratore(string nome = "Mario Rossi", TipoCollaboratore tipo = TipoCollaboratore.Partner) =>
        new(nome, $"{nome.Replace(" ", ".").ToLowerInvariant()}@test.it", tipo, CP.Domain.Collaboratori.Collaboratore.SezioniPredefinite, null, Adesso);

    internal static DatiCoupon Dati(string codice = "PARTNER10", ModoSconto modo = ModoSconto.Unico, decimal sconto = 10,
        DurataSconto durata = DurataSconto.SoloPrimoAnno, decimal? rinnovi = null, IReadOnlyList<Piattaforma>? piattaforme = null,
        Dictionary<int, decimal>? perProdotto = null, IReadOnlyList<Guid>? associati = null,
        BeneficiariCoupon beneficiari = BeneficiariCoupon.TuttiGliAssociati, IReadOnlyList<Guid>? scelti = null,
        TipoCoupon tipo = TipoCoupon.Cliente, TipoSconto tipoSconto = TipoSconto.Percentuale) =>
        new(codice, tipo, false, tipoSconto, modo, sconto, rinnovi, perProdotto ?? [], null, [], [], [], durata, beneficiari,
            associati ?? [], scelti ?? [], null, null, piattaforme ?? [Piattaforma.WooCommerce]);

    [Fact]
    public void Un_coupon_nuovo_e_del_portale_con_il_principale_tra_gli_associati()
    {
        var mario = Collaboratore();
        var c = new Coupon(Dati(codice: "partner10"), mario, Adesso);

        Assert.Equal("PARTNER10", c.Codice);
        Assert.True(c.GestitoDalPortale);
        Assert.True(c.GovernatoDalPortale);
        Assert.Equal("partner_cliente", c.TipoAffiliato);
        Assert.Equal(mario.Id, Assert.Single(c.Associati).CollaboratoreId);
        Assert.Equal(10, c.ScontoRinnovi); // senza rinnovi, lo sconto dei rinnovi è quello iniziale (come il vecchio portale)

        var lead = new Coupon(Dati(codice: "LEAD5", tipo: TipoCoupon.Segnalazione), Collaboratore("Anna Bianchi", TipoCollaboratore.Influencer), Adesso);
        Assert.Equal("influencer_contatto", lead.TipoAffiliato);
    }

    [Theory]
    [InlineData("ab c")]
    [InlineData("-INIZIO")]
    [InlineData("SCONTO€")]
    public void Il_codice_ammette_solo_lettere_numeri_punto_trattino_e_underscore(string codice) =>
        Assert.Throws<DomainException>(() => new Coupon(Dati(codice: codice), Collaboratore(), Adesso));

    [Fact]
    public void Gli_sconti_per_prodotto_sono_solo_percentuali_e_solo_su_WooCommerce()
    {
        var mario = Collaboratore();
        var perProdotto = new Dictionary<int, decimal> { [101] = 20, [102] = 15 };
        var stripe = Assert.Throws<DomainException>(() => new Coupon(Dati(modo: ModoSconto.PerProdotto, perProdotto: perProdotto,
            piattaforme: [Piattaforma.WooCommerce, Piattaforma.Stripe]), mario, Adesso));
        Assert.Contains("Stripe", stripe.Message);
        Assert.Throws<DomainException>(() => new Coupon(Dati(modo: ModoSconto.PerProdotto, perProdotto: perProdotto, tipoSconto: TipoSconto.Fisso), mario, Adesso));
        Assert.Throws<DomainException>(() => new Coupon(Dati(modo: ModoSconto.PerProdotto, perProdotto: new() { [101] = 120 }), mario, Adesso));

        var c = new Coupon(Dati(modo: ModoSconto.PerProdotto, perProdotto: perProdotto), mario, Adesso);
        Assert.Equal([101, 102], c.ProdottiInclusi);
        Assert.Equal(0, c.Sconto);
    }

    [Fact]
    public void Percentuali_oltre_il_100_e_rinnovi_senza_sconto_non_sono_ammessi()
    {
        var mario = Collaboratore();
        Assert.Throws<DomainException>(() => new Coupon(Dati(sconto: 101), mario, Adesso));
        Assert.Throws<DomainException>(() => new Coupon(Dati(durata: DurataSconto.AncheRinnovi), mario, Adesso));
        Assert.Throws<DomainException>(() => new Coupon(Dati(durata: DurataSconto.AncheRinnovi, rinnovi: 150), mario, Adesso));
        var fisso = new Coupon(Dati(sconto: 150, tipoSconto: TipoSconto.Fisso), mario, Adesso);
        Assert.Equal(150, fisso.Sconto);
    }

    [Fact]
    public void Il_codice_non_cambia_e_i_beneficiari_devono_essere_associati()
    {
        var mario = Collaboratore();
        var c = new Coupon(Dati(), mario, Adesso);
        Assert.Throws<DomainException>(() => c.Aggiorna(Dati(codice: "ALTRO"), mario, Adesso));
        Assert.Throws<DomainException>(() => c.Aggiorna(Dati(beneficiari: BeneficiariCoupon.Scelti, scelti: [Guid.NewGuid()]), mario, Adesso));
        Assert.Throws<DomainException>(() => c.Aggiorna(Dati(beneficiari: BeneficiariCoupon.Scelti), mario, Adesso));
    }

    [Fact]
    public void I_beneficiari_scelti_decidono_retrocessione_diretta_e_di_rete()
    {
        var mario = Collaboratore();
        var anna = Collaboratore("Anna Bianchi");
        var c = new Coupon(Dati(associati: [anna.Id], beneficiari: BeneficiariCoupon.Scelti, scelti: [anna.Id]), mario, Adesso);

        var (diretto, rete) = c.BeneficiariDi(mario.Id);
        Assert.False(diretto);
        Assert.Equal([anna.Id], rete);

        c.Aggiorna(Dati(associati: [anna.Id]), mario, Adesso);
        (diretto, rete) = c.BeneficiariDi(mario.Id);
        Assert.True(diretto);
        Assert.Equal([anna.Id], rete);
    }

    [Fact]
    public void La_policy_per_il_connettore_ha_lo_schema_versione_1()
    {
        var c = new Coupon(Dati(modo: ModoSconto.PerProdotto, perProdotto: new() { [101] = 20 }, durata: DurataSconto.AncheRinnovi), Collaboratore(), Adesso);
        var p = c.Politica();

        Assert.Equal(1, p.Version);
        Assert.Equal(c.Id.ToString(), p.CouponId);
        Assert.Equal("percent", p.DiscountType);
        Assert.Equal("product", p.Mode);
        Assert.Equal(20, p.Initial.Products["101"]);
        Assert.True(p.Renewal.Enabled);
        Assert.Equal(12, p.Renewal.StartsAfterMonths);
        Assert.Equal(20, p.Renewal.Products["101"]); // senza valori per i rinnovi valgono quelli iniziali
    }

    private static DatiImportati Importati(decimal sconto = 15, bool attivo = true) =>
        new("CCM-ROSSI", true, "partner", 55, null, TipoSconto.Percentuale, sconto, null, [], [], [], [], DurataSconto.SoloPrimoAnno, null, null, attivo, null);

    [Fact]
    public void Un_coupon_importato_segue_la_piattaforma_finche_non_ha_un_proprietario()
    {
        var c = Coupon.DaImportazione(Importati(), Adesso);
        Assert.False(c.GovernatoDalPortale);
        Assert.Equal(55, c.IdProprietarioWordPress);

        c.AggiornaDaImportazione(Importati(sconto: 20), Adesso);
        Assert.Equal(20, c.Sconto);

        var mario = Collaboratore();
        c.AssegnaProprietarioImportato(mario.Id, Adesso);
        Assert.True(c.GovernatoDalPortale);
        c.AggiornaDaImportazione(Importati(sconto: 30, attivo: false), Adesso);
        Assert.Equal(20, c.Sconto);
        Assert.True(c.Attivo);
        Assert.True(Assert.Single(c.Associati).RiceveCommissione);
    }

    [Theory]
    [InlineData("SEGNALAZIONE10", null, TipoCoupon.Segnalazione)]
    [InlineData("segnalazioni-rossi", "direct", TipoCoupon.Segnalazione)]
    [InlineData("ROSSI10", "lead", TipoCoupon.Segnalazione)]
    [InlineData("ROSSI10", null, TipoCoupon.Cliente)]
    public void Il_tipo_dei_coupon_importati_viene_dal_codice_o_dal_meta(string codice, string? dichiarato, TipoCoupon atteso) =>
        Assert.Equal(atteso, Coupon.TipoDaCodice(codice, dichiarato));

    [Fact]
    public void Un_evento_elaborato_non_conserva_i_dati_e_si_riprova_solo_dopo_un_errore()
    {
        var e = new EventoWebhook(Piattaforma.WooCommerce, "123", "order.created", "{\"billing\":{\"email\":\"cliente@test.it\"}}", Adesso);
        Assert.Throws<DomainException>(e.DaRiprovare);
        e.InAttesaDelMotore();
        Assert.Contains("cliente@test.it", e.Payload); // serve ancora al motore

        var c = new EventoWebhook(Piattaforma.WooCommerce, "124", "coupon.updated", "{\"code\":\"X\"}", Adesso);
        c.Fallito("errore");
        Assert.Equal(1, c.Tentativi);
        c.DaRiprovare();
        Assert.Equal(StatoEvento.Ricevuto, c.Stato);
        c.Elaborato(Adesso);
        Assert.Equal(EventoWebhook.PayloadRimosso, c.Payload);
        Assert.Equal(2, c.Tentativi);
    }

    [Fact]
    public void Un_collaboratore_gia_collegato_a_un_altro_utente_WordPress_non_si_ricollega()
    {
        var mario = Collaboratore();
        mario.CollegaWordPress(55, Adesso);
        mario.CollegaWordPress(55, Adesso);
        Assert.Throws<DomainException>(() => mario.CollegaWordPress(56, Adesso));
        Assert.Equal(55, mario.IdUtenteWordPress);
    }
}
