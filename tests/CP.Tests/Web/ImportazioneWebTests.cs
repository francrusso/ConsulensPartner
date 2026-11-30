using System.Security.Cryptography;
using System.Text;
using CP.Domain.Campagne;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Materiali;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Web.Importazione;
using CP.Web.Infrastruttura;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>
/// Importazione del vecchio portale (fase 7): un'esportazione completa ma finta, con tutte le 18 tabelle nel formato di
/// <c>COPY … CSV HEADER</c>, letta a vuoto, importata, ricontrollata e confrontata con il motore nuovo.
/// </summary>
public sealed class ImportazioneWebTests : IDisposable
{
    private readonly AppFactory _app = new();
    private readonly string _cartella = Path.Combine(Path.GetTempPath(), "cp-esportazione-" + Guid.NewGuid().ToString("N"));

    private const string Password = "Vecchia-Password-1!";
    private const string C1 = "11111111-0000-0000-0000-000000000001", C2 = "11111111-0000-0000-0000-000000000002";
    private const string U1 = "22222222-0000-0000-0000-000000000001", U2 = "22222222-0000-0000-0000-000000000002";
    private const string U3 = "22222222-0000-0000-0000-000000000003", U4 = "22222222-0000-0000-0000-000000000004";
    private const string R1 = "33333333-0000-0000-0000-000000000001", R2 = "33333333-0000-0000-0000-000000000002";
    private const string K1 = "44444444-0000-0000-0000-000000000001", K2 = "44444444-0000-0000-0000-000000000002";
    private const string P1 = "55555555-0000-0000-0000-000000000001", P2 = "55555555-0000-0000-0000-000000000002", P3 = "55555555-0000-0000-0000-000000000003";
    private const string S1 = "66666666-0000-0000-0000-000000000001", S2 = "66666666-0000-0000-0000-000000000002", S3 = "66666666-0000-0000-0000-000000000003";
    private const string M1 = "77777777-0000-0000-0000-000000000001", M2 = "77777777-0000-0000-0000-000000000002", M3 = "77777777-0000-0000-0000-000000000003";
    private const string M4 = "77777777-0000-0000-0000-000000000004", M5 = "77777777-0000-0000-0000-000000000005", M6 = "77777777-0000-0000-0000-000000000006";
    private const string M7 = "77777777-0000-0000-0000-000000000007";
    private const string CA1 = "88888888-0000-0000-0000-000000000001", D1 = "88888888-0000-0000-0000-000000000002", B1 = "88888888-0000-0000-0000-000000000003";
    private const string Q1 = "88888888-0000-0000-0000-000000000004", O1 = "88888888-0000-0000-0000-000000000005";
    private const string FileContratto = "aaaaaaaa-1111-2222-3333-444444444444.pdf", FileMateriale = "bbbbbbbb-1111-2222-3333-444444444444.pdf";
    private const string FileFirmatoDigitalmente = "dddddddd-1111-2222-3333-444444444444.pdf";
    private const string Codice = "REV-SABCDEF";
    private const string Data = "2026-03-01 10:00:00+00";

    public ImportazioneWebTests() => Directory.CreateDirectory(_cartella);

    public void Dispose()
    {
        _app.Dispose();
        if (Directory.Exists(_cartella)) Directory.Delete(_cartella, recursive: true);
    }

    // ---------------------------------------------------------------- Esportazione finta

    /// <summary>Un valore come lo scrive PostgreSQL: null = campo vuoto senza virgolette, il resto tra virgolette.</summary>
    private static string Riga(params object?[] valori) => string.Join(",", valori.Select(v => v switch
    {
        null => "",
        bool b => b ? "t" : "f",
        _ => "\"" + Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!.Replace("\"", "\"\"") + "\"",
    }));

    private void Scrivi(string tabella, string intestazione, params string[] righe) =>
        File.WriteAllText(Path.Combine(_cartella, $"{tabella}.csv"), string.Join("\n", [intestazione, .. righe]) + "\n");

    private static string Pdf(string testo) => Convert.ToBase64String(Encoding.ASCII.GetBytes($"%PDF-1.4\n{testo}\n%%EOF"));

    private void Esportazione(Action<Dictionary<string, string[]>>? modifica = null)
    {
        var hash = BCrypt.Net.BCrypt.HashPassword(Password, workFactor: 4);
        var digest = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Codice)));
        var regolaProdotto = """{"productRules":[{"wooProductId":100,"wooVariationId":null,"productName":"Contabilità","variationName":"","leadAmount":"30.00","directAmount":"50.00","renewalLeadAmount":"20.00","renewalDirectAmount":"40.00","networkLeadAmount":"5.00","networkDirectAmount":"10.00","renewalNetworkLeadAmount":"5.00","renewalNetworkDirectAmount":"8.00","billingMode":"manual","billingVariants":[],"serviceKey":"","serviceName":"","serviceCategory":"","valueMode":"fixed"}]}""";
        var dettaglioDiretto = """{"name":"Regola prodotto","calculationType":"product","paymentPhase":"initial","commissionType":"direct","customerOrigin":"direct","productBreakdown":[{"wooProductId":100,"wooVariationId":null,"productName":"Contabilità","variationName":"","quantity":1,"unitAmount":"50.00","valueMode":"fixed","configuredValue":50,"paymentPhase":"initial","periodSource":"order","startedAt":"2026-03-01T10:00:00","periodAt":"2026-03-01T10:00:00"}]}""";
        var t = new Dictionary<string, string[]>
        {
            ["collaborators"] =
            [
                "id,external_wp_user_id,name,email,type,parent_id,tracking_slug,portal_permissions,is_active,created_at,updated_at",
                Riga(C1, 15, "Studio Alfa", "alfa@vecchio.it", "partner", null, "alfa", """["dashboard","leads","network"]""", true, Data, Data),
                Riga(C2, null, "Mario Rossi", "mario@vecchio.it", "affiliate", C1, null, "[]", true, Data, Data),
            ],
            ["users"] =
            [
                "id,collaborator_id,name,email,password_hash,role,status,permissions,last_login_at,created_at,updated_at",
                Riga(U1, null, "Admin", "admin@vecchio.it", hash, "super_admin", "active", "[]", Data, Data, Data),
                Riga(U2, C1, "Studio Alfa", "alfa@vecchio.it", hash, "partner", "active", "[]", null, Data, Data),
                Riga(U3, null, "Conti", "conti@vecchio.it", hash, "accounting", "active", """["commissions","sales"]""", null, Data, Data),
                Riga(U4, C2, "Mario Rossi", "mario@vecchio.it", null, "partner", "invited", "[]", null, Data, Data),
            ],
            ["payout_rules"] =
            [
                "id,name,calculation_type,amount,percentage,currency,applies_to_renewals,configuration,is_default,is_active,created_at,updated_at",
                Riga(R1, "Regola prodotto", "product", null, null, "EUR", true, regolaProdotto, false, true, Data, Data),
                Riga(R2, "Dieci per cento", "percentage", null, "10.0000", "EUR", false, "{}", false, true, Data, Data),
            ],
            ["contracts"] =
            [
                "id,collaborator_id,payout_rule_id,number,type,status,is_recurring,starts_at,expires_at,renewal_configuration,terms,signed_file_key,signed_at,created_at,updated_at",
                Riga(K1, C1, R1, "CP-2026-001", "Partner", "signed_active", true, "2026-01-01 00:00:00+00", "2027-01-01 00:00:00+00",
                    """{"mode":"automatic","noticeDays":30,"tacitRenewal":true,"renewalMonths":12,"history":[{"previousExpiresAt":"2026-06-01T00:00:00.000Z","newExpiresAt":"2027-01-01T00:00:00.000Z","renewedAt":"2026-06-02T08:00:00.000Z","source":"manual"}]}""",
                    "Note, con \"virgolette\"\nsu due righe", FileContratto, Data, Data, Data),
                Riga(K2, C2, R1, "CP-2026-002", "Affiliato", "signed_active", false, "2026-01-01 00:00:00+00", null,
                    """{"mode":"manual","noticeDays":0,"tacitRenewal":false,"renewalMonths":12}""", null, FileFirmatoDigitalmente, Data, Data, Data),
            ],
            ["coupons"] =
            [
                "id,owner_collaborator_id,is_affiliate,affiliate_kind,coupon_type,external_wp_owner_id,code,discount_type,discount_amount,currency,product_scope,renewal_mode,payout_mode,maximum_redemptions,valid_from,valid_until,is_active,created_at,updated_at",
                Riga(P1, C1, true, "partner_cliente", "direct", 15, "ALFA10", "percent", "10.00", "EUR",
                    """{"managedBy":"portal","discountMode":"global","productDiscounts":{},"renewalProductDiscounts":{},"renewalDiscountAmount":5,"renewalStartAfterMonths":12,"productIds":[100],"excludedProductIds":[],"stripeProductIds":["prod_X"]}""",
                    "all_renewals", "selected", null, null, null, true, Data, Data),
                Riga(P2, C2, true, "affiliate_cliente", "direct", null, "MARIO-PROD", "percent", "0.00", "EUR",
                    """{"managedBy":"portal","discountMode":"product","productDiscounts":{"100":15,"200":"20"},"renewalProductDiscounts":{},"productIds":[],"excludedProductIds":[300],"stripeProductIds":[]}""",
                    "first_payment", "all", 50, null, "2027-12-31 23:59:59+00", true, Data, Data),
                Riga(P3, C1, true, "partner_contatto", "lead", null, "SEGNALAZIONIALFA", "percent", "5.00", "EUR", "{}", "first_payment", "selected", null, null, null, true, Data, Data),
            ],
            ["coupon_collaborators"] =
            [
                "id,coupon_id,collaborator_id,receives_commission,created_at,updated_at",
                Riga("99999999-0000-0000-0000-000000000001", P1, C1, true, Data, Data),
                Riga("99999999-0000-0000-0000-000000000002", P1, C2, false, Data, Data),
                Riga("99999999-0000-0000-0000-000000000003", P2, C2, true, Data, Data),
            ],
            ["coupon_platform_links"] =
            [
                "id,coupon_id,platform,external_coupon_id,external_promotion_code_id,status,external_snapshot,last_synced_at,last_error,created_at,updated_at",
                Riga("99999999-0000-0000-0000-000000000011", P1, "woocommerce", "501", null, "synced", """{"id":501,"usage_count":3}""", Data, null, Data, Data),
                Riga("99999999-0000-0000-0000-000000000012", P1, "stripe", null, null, "error", null, null, "Stripe non raggiungibile", Data, Data),
            ],
            ["sales"] =
            [
                "id,platform,external_id,collaborator_id,coupon_id,customer_email,customer_name,gross_total,net_total,currency,status,is_recurring,paid_at,external_payload,created_at,updated_at",
                Riga(S1, "woocommerce", "9001", C1, P1, "cliente@test.it", "Giulia Neri", "120.00", "110.00", "EUR", "completed", false, Data,
                    """{"date_paid_gmt":"2026-03-01T10:00:00","date_created_gmt":"2026-03-01T09:59:00","commissionPeriods":[{"productId":100,"variationId":0,"months":12,"startedAt":"2026-03-01T10:00:00","periodAt":"2026-03-01T10:00:00"}],"subscriptionAttributions":[],"manualCommissionAttribution":null,"line_items":[{"name":"Contabilità","product_id":100,"variation_id":0,"quantity":1,"total":"90.16"}]}""",
                    Data, Data),
                Riga(S2, "stripe", "cs_test_1", C1, P1, "stripe@test.it", null, "100.00", "122.00", "EUR", "paid", false, Data,
                    """{"created":1772359200,"subscription":null,"payment_intent":"pi_1"}""", Data, Data),
                Riga(S3, "woocommerce", "9002", C2, P2, "altro@test.it", "Luca Bianchi", "100.00", "100.00", "EUR", "processing", false, Data,
                    """{"date_paid_gmt":"2026-03-01T10:00:00","date_created_gmt":"2026-03-01T09:59:00","commissionPeriods":[],"subscriptionAttributions":[],"line_items":[{"name":"Contabilità","product_id":100,"variation_id":0,"quantity":1,"total":"85.00"}]}""",
                    Data, Data),
            ],
            ["commissions"] =
            [
                "id,sale_id,beneficiary_id,payout_rule_id,amount,currency,status,is_manual,reason,rule_snapshot,paid_at,payment_reference,payment_notes,deleted_at,created_at,updated_at",
                Riga(M1, S1, C1, R1, "50.00", "EUR", "paid", false, null, dettaglioDiretto, Data, "BON-1", null, null, Data, Data),
                Riga(M2, S2, C1, R2, "6.10", "EUR", "pending", false, "Da riesaminare: rimborso.",
                    """{"name":"Dieci per cento","calculationType":"percentage","percentage":"10.0000","paymentPhase":"initial","commissionType":"direct","originalCommissionAmount":"12.20","refundRatio":0.5,"refundReference":"ch_1"}""",
                    null, null, null, null, Data, Data),
                Riga(M3, null, C1, R1, "-5.00", "EUR", "pending", true, "Rettifica automatica per rimborso.",
                    $$"""{"paymentPhase":"adjustment","reversalOf":"{{M1}}","reversalReference":"ch_9","source":"rimborso","refundRatio":0.1,"originalCommissionAmount":"50.00"}""",
                    null, null, null, null, "2026-04-01 10:00:00+00", "2026-04-01 10:00:00+00"),
                Riga(M4, null, C2, null, "20.00", "EUR", "payable", true, "Bonus", null, null, null, null, null, Data, Data),
                Riga(M5, S3, C2, R1, "50.00", "EUR", "pending", false, null, dettaglioDiretto, null, null, null, null, Data, Data),
                Riga(M6, S3, C1, R1, "10.00", "EUR", "pending", false, "Retrocessione rete da Mario Rossi.",
                    $$"""{"name":"Regola prodotto","calculationType":"product","paymentPhase":"initial","commissionType":"network","sourceCollaboratorId":"{{C2}}","customerOrigin":"direct","productBreakdown":[]}""",
                    null, null, null, null, Data, Data),
                Riga(M7, null, C2, null, "1.00", "EUR", "cancelled", true, null, null, null, null, null, Data, Data, Data),
            ],
            ["leads"] =
            [
                "id,collaborator_id,coupon_id,first_name,last_name,email,phone,company,vat_number,service,notes,status,admin_notes,created_at,updated_at",
                Riga("aaaaaaaa-0000-0000-0000-000000000001", C1, P3, "Anna", "Verdi", "anna@test.it", "333", null, null, "Contabilità", "Chiamare la sera", "contacted", "Chiamata fatta", Data, Data),
            ],
            ["materials"] =
            [
                "id,title,description,category,version,original_filename,mime_type,size_bytes,file_key,external_url,visibility,collaborator_ids,is_active,deleted_at,created_at,updated_at",
                Riga("bbbbbbbb-0000-0000-0000-000000000001", "Listino", null, "Commerciale", "2026", "listino.pdf", "application/pdf", 40, FileMateriale, null, "selected", $"[\"{C1}\"]", true, null, Data, Data),
                Riga("bbbbbbbb-0000-0000-0000-000000000002", "Video", "Presentazione", "Formazione", null, null, null, null, null, "https://esempio.it/video", "all", "[]", true, null, Data, Data),
            ],
            ["partner_campaigns"] =
            [
                "id,partner_id,name,config,is_active,deleted_at,revision,created_at,updated_at",
                Riga(CA1, C1, "Revolut", """{"trialProducts":{"forfettario":43109,"semplificato":43110,"ordinario":43111},"openingProductId":43112,"annualProductIds":[6641]}""", true, null, 1, Data, Data),
            ],
            ["partner_code_deliveries"] =
            [
                "id,campaign_id,name,allocation,expires_at,created_at,updated_at",
                Riga(D1, CA1, "Consegna 1", """{"standard":1,"plus":0,"premium":0,"metal":0,"ultra":0}""", null, Data, Data),
            ],
            ["partner_code_batches"] =
            [
                "id,campaign_id,tier,revolut_plan,delivery_id,name,is_active,deleted_at,revision,quantity,expires_at,sync_status,last_synced_at,created_at,updated_at",
                Riga(B1, CA1, "base", "standard", D1, "Lotto 1", true, null, 1, 1, null, "synced", Data, Data, Data),
            ],
            ["partner_campaign_codes"] =
            [
                "id,batch_id,digest,label,raw_code,tier,expires_at,expires_override,note,is_active,deleted_at,revision,snapshot,created_at,updated_at",
                Riga(Q1, B1, digest, "REV-S…DEF", Codice, null, null, false, "", true, null, 0,
                    """{"trialOrderId":7001,"customerEmail":"cliente@test.it","trialRegime":"forfettario","creditGrantedCents":5000}""", Data, Data),
            ],
            ["partner_campaign_operations"] =
            [
                "id,campaign_id,entity_id,scope,action,payload,before,status,last_error,created_at,updated_at",
                Riga(O1, CA1, B1, "batch", "edit", """{"revision":1,"name":"Lotto 1","expiresAt":null}""", "{}", "done", null, Data, Data),
            ],
            ["private_files"] =
            [
                "key,content_base64,created_at",
                Riga($"contracts/{FileContratto}", Pdf("contratto firmato"), Data),
                Riga($"materials/{FileMateriale}", Pdf("listino"), Data),
                // Firmato digitalmente (.p7m) ma caricato come ".pdf" nel vecchio portale.
                Riga($"contracts/{FileFirmatoDigitalmente}", Convert.ToBase64String(AnagraficheWebTests.P7m(Encoding.ASCII.GetBytes("%PDF-1.4\nfirmato\n%%EOF"))), Data),
            ],
            ["audit_logs"] =
            [
                "id,actor_user_id,action,entity_type,entity_id,before,after,ip_address,created_at",
                Riga("cccccccc-0000-0000-0000-000000000001", U1, "commission.paid", "commission", M1, "{}", """{"status":"paid"}""", "127.0.0.1", Data),
            ],
        };
        modifica?.Invoke(t);
        foreach (var (tabella, righe) in t) Scrivi(tabella, righe[0], righe[1..]);
        Scrivi("conteggi", "tabella,righe", t.Select(x => $"{x.Key},{x.Value.Length - 1}").ToArray());
    }

    private async Task<T> Con<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _app.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    // ---------------------------------------------------------------- Test

    [Fact]
    public void Il_CSV_di_PostgreSQL_distingue_NULL_dal_testo_vuoto_e_tiene_virgolette_e_a_capo()
    {
        var t = TabellaCsv.Leggi("prova", "﻿a,b,c\r\n,\"\",\"x, \"\"y\"\"\nz\"\r\n1,2,3\n");
        Assert.Equal(2, t.Righe.Count);
        Assert.Null(t.Righe[0].Testo("a"));
        Assert.Equal("", t.Righe[0].Testo("b"));
        Assert.Equal("x, \"y\"\nz", t.Righe[0].Testo("c"));
        Assert.Equal("3", t.Righe[1].Testo("c"));
        Assert.Equal(new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc), RigaCsv.Istante("2026-03-01 10:00:00.123+01")!.Value.AddMilliseconds(-123));
        Assert.Throws<FormatException>(() => TabellaCsv.Leggi("rotta", "a,b\n1\n"));
    }

    [Fact]
    public async Task Nei_test_una_transazione_aperta_a_mano_fallisce_come_su_SQL_Server()
    {
        // La protezione dell'AppFactory: senza la strategia di esecuzione EF rifiuta il salvataggio, come in produzione.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _app.ConDb(async db =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            db.Collaboratori.Add(new CP.Domain.Collaboratori.Collaboratore("Prova", "prova@test.it", CP.Domain.Collaboratori.TipoCollaboratore.Partner,
                CP.Domain.Collaboratori.Collaboratore.SezioniPredefinite, null, DateTime.UtcNow));
            return await db.SaveChangesAsync();
        }));
        Assert.Contains("does not support user-initiated transactions", ex.Message);
    }

    [Fact]
    public async Task La_prova_a_vuoto_converte_tutto_senza_toccare_il_database()
    {
        Esportazione();
        var p = await Con(s => s.GetRequiredService<ImportazioneVecchioPortale>().LeggiAsync(_cartella));

        Assert.Empty(p.Scarti);
        Assert.All(ImportazioneVecchioPortale.Tabelle, t => Assert.Equal(p.Attese[t], p.Lette[t]));
        Assert.Equal(p.Lette, p.Importabili);
        Assert.False(await _app.ConDb(db => db.Collaboratori.AnyAsync()));

        // Regola per prodotto con importi di rete e rinnovi; contratto con rinnovo tacito, storico e PDF.
        var riga = Assert.Single(p.Regole.Single(r => r.Nome == "Regola prodotto").Righe);
        Assert.Equal((50m, 30m, 40m, 10m, 8m), (riga.Importi.Diretto, riga.Importi.Lead, riga.Importi.RinnovoDiretto, riga.Importi.ReteDiretto, riga.Importi.RinnovoReteDiretto));
        var k1 = p.Contratti.Single(c => c.Numero == "CP-2026-001");
        Assert.Equal((true, 12, ModalitaRinnovo.Automatico, 30), (k1.RinnovoTacito, k1.MesiRinnovo, k1.ModalitaRinnovo, k1.GiorniPreavviso));
        Assert.Equal(OrigineRinnovo.Manuale, Assert.Single(k1.StoricoRinnovi).Origine);
        Assert.Equal($"contratti/{FileContratto}", k1.FileFirmato);
        Assert.Contains("\"virgolette\"\nsu due", k1.Termini);
        Assert.Equal("contratti/dddddddd-1111-2222-3333-444444444444.p7m", p.Contratti.Single(c => c.Numero == "CP-2026-002").FileFirmato);

        // Coupon: sconto unico con rinnovi, per prodotto con esclusioni, di segnalazione dal codice.
        var alfa = p.Coupon.Single(c => c.Codice == "ALFA10");
        Assert.Equal((ModoSconto.Unico, 10m, 5m, DurataSconto.AncheRinnovi, true), (alfa.Modo, alfa.Sconto, alfa.ScontoRinnovi, alfa.Durata, alfa.GestitoDalPortale));
        Assert.Equal(2, alfa.Associati.Count);
        Assert.Equal(3, alfa.Collegamenti.Single(l => l.Piattaforma == Piattaforma.WooCommerce).UtilizziEsterni);
        var mario = p.Coupon.Single(c => c.Codice == "MARIO-PROD");
        Assert.Equal((ModoSconto.PerProdotto, 15m, 20m, BeneficiariCoupon.TuttiGliAssociati), (mario.Modo, mario.ScontiProdotto[100], mario.ScontiProdotto[200], mario.Beneficiari));
        Assert.Equal(TipoCoupon.Segnalazione, p.Coupon.Single(c => c.Codice == "SEGNALAZIONIALFA").Tipo);

        // Vendite: righe e base A3 da WooCommerce; Stripe con il rimborso del vecchio motore (A1).
        var s1 = p.Vendite.Single(v => v.IdEsterno == "9001");
        Assert.Equal((90.16m, 110m, 1), (s1.Base, s1.Totale, s1.Periodi.Count));
        var s2 = p.Vendite.Single(v => v.IdEsterno == "cs_test_1");
        Assert.Equal((12200L, 6100L, "pi_1"), (s2.CentesimiAddebitati, s2.CentesimiRimborsati, s2.PagamentoStripe));
        Assert.Contains(p.Avvisi, a => a.Contains("cs_test_1") && a.Contains("A3"));

        // Commissioni: tipi dal rule_snapshot.
        Assert.Equal(TipoCommissione.Diretta, p.Commissioni.Single(c => c.Id == Guid.Parse(M1)).Tipo);
        var rettifica = p.Commissioni.Single(c => c.Id == Guid.Parse(M3));
        Assert.Equal((TipoCommissione.Rettifica, Guid.Parse(M1), "ch_9"), (rettifica.Tipo, rettifica.StornoDiId!.Value, rettifica.RiferimentoStorno));
        Assert.Equal(TipoCommissione.Manuale, p.Commissioni.Single(c => c.Id == Guid.Parse(M4)).Tipo);
        var rete = p.Commissioni.Single(c => c.Id == Guid.Parse(M6));
        Assert.Equal((TipoCommissione.Rete, Guid.Parse(C2)), (rete.Tipo, rete.Dettaglio!.CollaboratoreOrigineId!.Value));

        // Utenti: ruoli, permessi, invitato senza password.
        Assert.True(p.Utenti.Single(u => u.Email == "admin@vecchio.it").Amministratore);
        Assert.Equal([CP.Domain.Accessi.PermessoStaff.Vendite, CP.Domain.Accessi.PermessoStaff.Commissioni], p.Utenti.Single(u => u.Email == "conti@vecchio.it").Permessi.Order());
        Assert.Null(p.Utenti.Single(u => u.Email == "mario@vecchio.it").HashPassword);

        // Campagne: il codice in chiaro diventa cifrato; gli utilizzi letti, i crediti no (decisione 7).
        var codice = Assert.Single(p.Codici);
        Assert.NotNull(codice.CodiceProtetto);
        Assert.DoesNotContain(Codice, codice.CodiceProtetto);
        Assert.Equal((7001L, "forfettario"), (codice.Utilizzo.OrdineProvaId, codice.Utilizzo.Regime));
        Assert.Equal(1, p.Consegne.Single().Ripartizione[PianoRevolut.Standard]);
        Assert.Equal(StatoOperazione.Completata, Assert.Single(p.Operazioni).Stato);

        var rapporto = ComandiPassaggio.Rapporto(p, prova: true).ToString();
        Assert.Contains("PROVA A VUOTO", rapporto);
        Assert.Contains("Righe scartate: 0", rapporto);
    }

    [Fact]
    public async Task Le_righe_che_non_si_convertono_si_scartano_con_il_motivo_e_bloccano_l_importazione()
    {
        Esportazione(t =>
        {
            // Vendita con una piattaforma sconosciuta: si scartano lei e le sue commissioni.
            t["sales"][3] = t["sales"][3].Replace("\"woocommerce\"", "\"amazon\"");
            // Una riga in meno nel file rispetto a conteggi.csv: la si vede nel rapporto.
            t["leads"] = [t["leads"][0]];
        });
        File.WriteAllText(Path.Combine(_cartella, "conteggi.csv"), File.ReadAllText(Path.Combine(_cartella, "conteggi.csv")).Replace("leads,0", "leads,1"));
        var p = await Con(s => s.GetRequiredService<ImportazioneVecchioPortale>().LeggiAsync(_cartella));

        Assert.Contains(p.Scarti, s => s.Tabella == "sales" && s.Id == S3 && s.Motivo.Contains("piattaforma"));
        Assert.Contains(p.Scarti, s => s.Tabella == "commissions" && s.Id == M5 && s.Motivo.Contains("vendita"));
        Assert.Contains("righe mancanti nel file", ComandiPassaggio.Rapporto(p, prova: true).ToString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Con(async s =>
        {
            await s.GetRequiredService<ImportazioneVecchioPortale>().ImportaAsync(p);
            return true;
        }));
        Assert.False(await _app.ConDb(db => db.Collaboratori.AnyAsync()));
    }

    [Fact]
    public async Task L_importazione_scrive_tutto_i_controlli_tornano_e_le_password_bcrypt_funzionano()
    {
        Esportazione();
        var uscita = new StringWriter();
        var esito = await ComandiPassaggio.EseguiAsync(_app.Services, ["importa", _cartella], uscita);
        Assert.True(esito == 0, uscita.ToString());
        Assert.Contains("Tutto torna", uscita.ToString());

        Assert.Equal(7, await _app.ConDb(db => db.Commissioni.CountAsync()));
        Assert.Equal("Studio Alfa", (await _app.ConDb(db => db.Collaboratori.SingleAsync(c => c.Id == Guid.Parse(C1)))).Nome);
        var materiale = await _app.ConDb(db => db.Materiali.SingleAsync(m => m.Titolo == "Listino"));
        Assert.True(File.Exists(Path.Combine(_app.CartellaArchivio, materiale.File!.Chiave)));
        Assert.Equal([Guid.Parse(C1)], materiale.Destinatari);
        Assert.Equal(VisibilitaMateriale.Selezionati, materiale.Visibilita);

        // Il partner entra con la sua vecchia password e vede il suo portale.
        var partner = _app.CreateClient();
        await partner.Accedi("alfa@vecchio.it", Password);
        Assert.Contains("Buongiorno, Studio Alfa", await (await partner.GetAsync("/Portale")).Testo());
        // Lo staff con i permessi del vecchio portale; l'invitato non ha password.
        var staff = _app.CreateClient();
        await staff.Accedi("conti@vecchio.it", Password);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await staff.GetAsync("/Commissioni")).StatusCode);
        Assert.Contains("/Account/AccessoNegato", (await staff.GetAsync("/Collaboratori")).RequestMessage!.RequestUri!.PathAndQuery);

        // Una seconda importazione sullo stesso database non si fa.
        var seconda = new StringWriter();
        Assert.Equal(1, await ComandiPassaggio.EseguiAsync(_app.Services, ["importa", _cartella], seconda));
        Assert.Contains("database vuoto", seconda.ToString());
    }

    [Fact]
    public async Task Confronto_col_motore_e_ricalcolo_in_attesa_senza_applica_non_salvano_nulla()
    {
        // La diretta della vendita 9002 corretta a mano nel vecchio portale (40 € invece di 50): il motore non la tocca (A4).
        Esportazione(t => t["commissions"][5] = t["commissions"][5].Replace("\"50.00\",\"EUR\",\"pending\",f,", "\"40.00\",\"EUR\",\"pending\",t,"));
        Assert.Equal(0, await ComandiPassaggio.EseguiAsync(_app.Services, ["importa", _cartella], new StringWriter()));
        var prima = await _app.ConDb(db => db.Commissioni.AsNoTracking().OrderBy(c => c.Id).Select(c => new { c.Id, c.Importo, c.Stato }).ToListAsync());
        var rapporto = Path.Combine(_cartella, "confronto.csv");

        var (vendite, differenze, _) = await Con(s => s.GetRequiredService<ServizioVendite>().ConfrontaAsync());
        Assert.Equal(3, vendite);
        // La vendita 9001 dà al partner gli stessi 50 € del vecchio motore; la manuale corretta a mano è solo informativa.
        Assert.DoesNotContain(differenze, d => d.Vendita == "9001" && d.BeneficiarioId == Guid.Parse(C1));
        var manuale = Assert.Single(differenze, d => d.Vendita == "9002" && d.BeneficiarioId == Guid.Parse(C2));
        Assert.Equal((40m, 50m, true), (manuale.Importata!.Value, manuale.Calcolata!.Value, manuale.Informativa));
        var uscita = new StringWriter();
        await ComandiPassaggio.EseguiAsync(_app.Services, ["confronta-motore", "--rapporto", rapporto], uscita);
        Assert.StartsWith("piattaforma,vendita,", File.ReadAllText(rapporto).TrimStart('﻿'));

        // Ricalcolo controllato: la base Stripe si rilegge (122 € con 22 € di IVA → 100 €), ma senza --applica nulla cambia.
        _app.Stripe.Oggetti["cs_test_1"] = System.Text.Json.JsonDocument.Parse(
            """{"id":"cs_test_1","amount_total":12200,"total_details":{"amount_tax":2200,"amount_shipping":0}}""").RootElement.Clone();
        var anteprima = new StringWriter();
        await ComandiPassaggio.EseguiAsync(_app.Services, ["ricalcola-in-attesa", "--rapporto", Path.Combine(_cartella, "ricalcolo.csv")], anteprima);
        Assert.Contains("nulla è stato salvato", anteprima.ToString());
        var dopo = await _app.ConDb(db => db.Commissioni.AsNoTracking().OrderBy(c => c.Id).Select(c => new { c.Id, c.Importo, c.Stato }).ToListAsync());
        Assert.Equal(prima, dopo);
        Assert.Equal(122m, (await _app.ConDb(db => db.Vendite.SingleAsync(v => v.IdEsterno == "cs_test_1"))).Base);
    }
}
