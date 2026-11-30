using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using CP.Domain.Campagne;
using CP.Domain.Collaboratori;
using CP.Domain.Common;
using CP.Domain.Contratti;
using CP.Domain.Coupons;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Domain.Registro;
using CP.Domain.RegoleEconomiche;
using CP.Domain.Vendite;
using CP.Web.Infrastruttura;

namespace CP.Web.Importazione;

/// <summary>
/// Conversione delle righe esportate dal vecchio portale (PostgreSQL) nelle entità di ConsulensPartner. Funzioni pure: un
/// valore che non si può convertire lancia <see cref="FormatException"/> o <see cref="DomainException"/> e la riga si scarta
/// con il motivo; le scelte che cambiano qualcosa senza scartare finiscono negli avvisi.
/// </summary>
public static partial class ConversioniVecchioPortale
{
    // ---------------------------------------------------------------- Collaboratori e regole

    public static Collaboratore Collaboratore(RigaCsv r)
    {
        var tipo = Domain.Collaboratori.NomiCollaboratori.TipoDaVecchioPortale(r.Obbligatorio("type"))
                   ?? throw new FormatException($"tipo collaboratore sconosciuto ({r.Testo("type")}).");
        var sezioni = NomiCollaboratori.SezioniDaVecchioPortale(Stringhe(r.Json("portal_permissions")));
        return Domain.Collaboratori.Collaboratore.Importato(r.Guid("id"), r.Obbligatorio("name"), r.Obbligatorio("email"), tipo, sezioni,
            r.Testo("tracking_slug"), r.GuidFacoltativo("parent_id"), r.Booleano("is_active"), r.InteroFacoltativo("external_wp_user_id"),
            r.Data("created_at"), r.Data("updated_at"));
    }

    public static RegolaEconomica Regola(RigaCsv r)
    {
        var tipo = r.Obbligatorio("calculation_type") switch
        {
            "fixed" => TipoCalcolo.Fisso,
            "percentage" => TipoCalcolo.Percentuale,
            "product" => TipoCalcolo.PerProdotto,
            var t => throw new FormatException($"tipo di calcolo sconosciuto ({t})."),
        };
        var rinnovi = r.Booleano("applies_to_renewals");
        var config = r.Json("configuration");
        var righe = new List<RigaProdotto>();
        if (tipo == TipoCalcolo.PerProdotto)
            foreach (var p in Elenco(config, "productRules"))
                righe.Add(RigaProdotto(p));
        var valore = tipo switch { TipoCalcolo.Fisso => r.DecimaleFacoltativo("amount"), TipoCalcolo.Percentuale => r.DecimaleFacoltativo("percentage"), _ => null };
        var dati = new DatiRegola(r.Obbligatorio("name"), tipo, valore, rinnovi,
            tipo != TipoCalcolo.PerProdotto && rinnovi ? Numero(config, "renewalValue") : null,
            righe, r.Booleano("is_default"), r.Booleano("is_active"), r.Testo("currency") ?? "EUR");
        return RegolaEconomica.Importata(r.Guid("id"), dati, r.Data("created_at"), r.Data("updated_at"));
    }

    /// <summary>
    /// Una riga di <c>configuration.productRules</c>. Gli importi dei rinnovi e di rete possono mancare nelle regole più
    /// vecchie: come nel motore di allora, il rinnovo ricopia la prima vendita e la rete vale zero.
    /// </summary>
    internal static RigaProdotto RigaProdotto(JsonElement p)
    {
        var diretto = Numero(p, "directAmount") ?? 0;
        var lead = Numero(p, "leadAmount") ?? 0;
        var reteDiretto = Numero(p, "networkDirectAmount") ?? 0;
        var reteLead = Numero(p, "networkLeadAmount") ?? 0;
        var importi = new ImportiRiga(diretto, lead, Numero(p, "renewalDirectAmount") ?? diretto, Numero(p, "renewalLeadAmount") ?? lead,
            reteDiretto, reteLead, Numero(p, "renewalNetworkDirectAmount") ?? reteDiretto, Numero(p, "renewalNetworkLeadAmount") ?? reteLead);
        var automatica = Testo(p, "billingMode") == "automatic";
        var varianti = Elenco(p, "billingVariants").Select(v => new VarianteFatturazione(Intero(v, "wooVariationId") ?? 0, Testo(v, "label") ?? "",
            Numero(v, "months") ?? 0)).ToList();
        return new RigaProdotto(Intero(p, "wooProductId") ?? 0, Intero(p, "wooVariationId"), Testo(p, "productName") ?? "", Testo(p, "variationName"),
            Testo(p, "valueMode") == "percentage" ? ModoValore.Percentuale : ModoValore.Fisso,
            automatica ? Fatturazione.Automatica : Fatturazione.Manuale, varianti, importi,
            Testo(p, "serviceKey"), Testo(p, "serviceName"), Testo(p, "serviceCategory"));
    }

    public static Contratto Contratto(RigaCsv r, Func<string, string?> fileContratto)
    {
        var stato = r.Obbligatorio("status") switch
        {
            "to_review" => StatoContratto.DaVisionare,
            "sent_for_signature" => StatoContratto.InviatoPerFirma,
            "signed_active" => StatoContratto.FirmatoAttivo,
            "expired" => StatoContratto.Scaduto,
            var s => throw new FormatException($"stato contratto sconosciuto ({s})."),
        };
        var config = r.Json("renewal_configuration");
        var tacito = r.Booleano("is_recurring") && Vero(config, "tacitRenewal");
        var modalita = tacito ? ModalitaRinnovo.Automatico : Testo(config, "mode") switch
        {
            "automatic" => ModalitaRinnovo.Automatico,
            "approval" or "with_approval" or "approval_required" => ModalitaRinnovo.Approvazione,
            _ => ModalitaRinnovo.Manuale,
        };
        var mesi = Intero(config, "renewalMonths") is { } m and >= 1 and <= 120 ? m : 12;
        var dati = new DatiContratto(r.Obbligatorio("number"), r.Obbligatorio("type"), stato, r.GuidFacoltativo("payout_rule_id"),
            r.Data("starts_at"), r.DataFacoltativa("expires_at"), r.Booleano("is_recurring"), tacito, tacito ? mesi : null, modalita,
            Math.Max(0, Intero(config, "noticeDays") ?? 0), r.Testo("terms"));
        var storico = Elenco(config, "history").Select(h => new RinnovoContratto(
            Istante(Testo(h, "previousExpiresAt")) ?? throw new FormatException("storico rinnovi senza scadenza precedente."),
            Istante(Testo(h, "newExpiresAt")) ?? throw new FormatException("storico rinnovi senza nuova scadenza."),
            Istante(Testo(h, "renewedAt")) ?? throw new FormatException("storico rinnovi senza data."),
            Testo(h, "source") == "manual" ? OrigineRinnovo.Manuale : OrigineRinnovo.Automatico)).ToList();
        var file = r.Testo("signed_file_key") is { } k ? fileContratto(k) : null;
        return Domain.Contratti.Contratto.Importato(r.Guid("id"), r.Guid("collaborator_id"), dati, file, r.DataFacoltativa("signed_at"), storico,
            r.Data("created_at"), r.Data("updated_at"));
    }

    // ---------------------------------------------------------------- Coupon

    public static AssociazioneCoupon Associazione(RigaCsv r) => new(r.Guid("collaborator_id"), r.Booleano("receives_commission"));

    public static CollegamentoPiattaforma Collegamento(RigaCsv r)
    {
        var piattaforma = PiattaformaDa(r.Obbligatorio("platform"));
        var stato = r.Obbligatorio("status") switch
        {
            "synced" => StatoCollegamento.Sincronizzato,
            "error" or "conflict" => StatoCollegamento.Errore,
            _ => StatoCollegamento.InAttesa,
        };
        var foto = r.Json("external_snapshot");
        var utilizzi = Intero(foto, "usage_count") ?? Intero(foto, "times_redeemed") ?? 0;
        return CollegamentoPiattaforma.Importato(r.Guid("id"), piattaforma, r.Testo("external_coupon_id"), r.Testo("external_promotion_code_id"),
            stato, foto?.GetRawText(), utilizzi, r.DataFacoltativa("last_synced_at"), r.Testo("last_error"));
    }

    public static Coupon Coupon(RigaCsv r, IEnumerable<AssociazioneCoupon> associati, IEnumerable<CollegamentoPiattaforma> collegamenti, List<string> avvisi)
    {
        var codice = r.Obbligatorio("code");
        var scope = r.Json("product_scope");
        var tipoSconto = r.Obbligatorio("discount_type") == "percent" ? TipoSconto.Percentuale : TipoSconto.Fisso;
        var scontiProdotto = Percentuali(scope, "productDiscounts");
        var perProdotto = Testo(scope, "discountMode") == "product" && scontiProdotto.Count > 0;
        var importo = r.Decimale("discount_amount");
        var sconto = perProdotto ? 0 : importo;
        if (r.DataFacoltativa("valid_from") is { } da && da > DateTime.UtcNow)
            avvisi.Add($"coupon {codice}: valido dal {da:dd/MM/yyyy}, data che ConsulensPartner non gestisce (il coupon vale subito).");
        return Domain.Coupons.Coupon.Importato(r.Guid("id"), codice, r.GuidFacoltativo("owner_collaborator_id"), r.Booleano("is_affiliate"),
            r.Testo("affiliate_kind"), Domain.Coupons.Coupon.TipoDaCodice(codice, r.Testo("coupon_type")), tipoSconto,
            perProdotto ? ModoSconto.PerProdotto : ModoSconto.Unico, sconto, Numero(scope, "renewalDiscountAmount") is { } rin and > 0 ? rin : sconto,
            r.Testo("currency"), scontiProdotto, Percentuali(scope, "renewalProductDiscounts"), Interi(scope, "productIds"), Interi(scope, "excludedProductIds"),
            Stringhe(Proprieta(scope, "stripeProductIds")),
            r.Obbligatorio("renewal_mode") == "all_renewals" ? DurataSconto.AncheRinnovi : DurataSconto.SoloPrimoAnno,
            r.Obbligatorio("payout_mode") == "all" ? BeneficiariCoupon.TuttiGliAssociati : BeneficiariCoupon.Scelti,
            r.InteroFacoltativo("maximum_redemptions"), r.DataFacoltativa("valid_until"), r.Booleano("is_active"),
            Testo(scope, "managedBy") == "portal", r.InteroFacoltativo("external_wp_owner_id"), associati, collegamenti,
            r.Data("created_at"), r.Data("updated_at"));
    }

    // ---------------------------------------------------------------- Vendite e commissioni

    /// <summary>
    /// Vendita con la fotografia compatta del vecchio portale (<c>compactWooSalePayload</c>, <c>compactStripeSalePayload</c>).
    /// WooCommerce: righe, decorrenze e attribuzioni come dall'ordine, base A3 = totale delle righe. Stripe: la vecchia
    /// fotografia non ha l'IVA, quindi la base resta il totale finché il ricalcolo controllato non la rilegge da Stripe.
    /// </summary>
    public static Vendita Vendita(RigaCsv r, decimal quotaRimborsata, List<string> avvisi)
    {
        var piattaforma = PiattaformaDa(r.Obbligatorio("platform"));
        var idEsterno = r.Obbligatorio("external_id");
        var payload = r.Json("external_payload");
        var totale = r.Decimale("net_total");
        var creata = r.Data("created_at");
        DatiVendita dati;
        long addebitati = 0, rimborsati = 0;
        if (piattaforma == Piattaforma.WooCommerce)
        {
            var ordine = LetturaVendite.Ordine(OrdineDaFotografia(idEsterno, payload));
            var manuale = Proprieta(payload, "manualCommissionAttribution") is { ValueKind: JsonValueKind.Object } m ? LetturaVendite.Manuale(m) : null;
            var baseVendita = ordine.Righe.Count > 0 ? ordine.BaseRighe : totale;
            if (ordine.Righe.Count == 0) avvisi.Add($"vendita WooCommerce #{idEsterno}: senza righe nella fotografia, base = totale.");
            dati = new DatiVendita(piattaforma, idEsterno, r.GuidFacoltativo("collaborator_id"), r.GuidFacoltativo("coupon_id"), r.Testo("customer_email"),
                r.Testo("customer_name"), r.Decimale("gross_total"), totale, baseVendita, r.Testo("currency") ?? "EUR", r.Obbligatorio("status"),
                r.Booleano("is_recurring"), r.DataFacoltativa("paid_at"), ordine.CreatoIl ?? creata, ordine.Righe, ordine.Periodi, ordine.Attribuzioni, manuale);
        }
        else
        {
            var creataStripe = Intero(payload, "created") is { } sec and > 0 ? DateTimeOffset.FromUnixTimeSeconds(sec).UtcDateTime : creata;
            dati = new DatiVendita(piattaforma, idEsterno, r.GuidFacoltativo("collaborator_id"), r.GuidFacoltativo("coupon_id"), r.Testo("customer_email"),
                r.Testo("customer_name"), r.Decimale("gross_total"), totale, totale, r.Testo("currency") ?? "EUR", r.Obbligatorio("status"),
                r.Booleano("is_recurring"), r.DataFacoltativa("paid_at"), creataStripe, [], [], [], null,
                Testo(payload, "subscription"), Testo(payload, "payment_intent"));
            addebitati = (long)Math.Round(totale * 100, MidpointRounding.AwayFromZero);
            rimborsati = (long)Math.Round(addebitati * Math.Clamp(quotaRimborsata, 0, 1), MidpointRounding.AwayFromZero);
        }
        return Domain.Vendite.Vendita.Importata(r.Guid("id"), dati, addebitati, rimborsati, creata, r.Data("updated_at"));
    }

    /// <summary>La fotografia compatta rimessa nella forma di un ordine WooCommerce, per leggerla come gli ordini veri.</summary>
    internal static JsonElement OrdineDaFotografia(string id, JsonElement? payload)
    {
        var o = new JsonObject { ["id"] = id };
        if (payload is { ValueKind: JsonValueKind.Object } p)
        {
            foreach (var (vecchio, nuovo) in new[] { ("line_items", "line_items"), ("commissionPeriods", "consulens_commission_periods"),
                         ("subscriptionAttributions", "consulens_subscription_attributions"), ("date_paid_gmt", "date_paid_gmt"), ("date_created_gmt", "date_created_gmt") })
                if (p.TryGetProperty(vecchio, out var v) && v.ValueKind != JsonValueKind.Null) o[nuovo] = JsonNode.Parse(v.GetRawText());
        }
        return JsonDocument.Parse(o.ToJsonString()).RootElement.Clone();
    }

    /// <summary>Quota rimborsata di una vendita Stripe, dalle commissioni del vecchio motore (<c>refundRatio</c>).</summary>
    public static decimal QuotaRimborsata(IEnumerable<RigaCsv> commissioni)
    {
        decimal cumulata = 0, rettifiche = 0;
        foreach (var c in commissioni)
        {
            var s = c.Json("rule_snapshot");
            if (Numero(s, "refundRatio") is not { } q) continue;
            if (Testo(s, "paymentPhase") == "adjustment") rettifiche += q;
            else cumulata = Math.Max(cumulata, q);
        }
        return Math.Clamp(Math.Max(cumulata, rettifiche), 0, 1);
    }

    public static Commissione Commissione(RigaCsv r)
    {
        var s = r.Json("rule_snapshot");
        var manuale = r.Booleano("is_manual");
        var fase = FaseDa(Testo(s, "paymentPhase"));
        var tipo = fase == FaseCommissione.Rettifica || Testo(s, "reversalOf") is not null ? TipoCommissione.Rettifica
            : Testo(s, "commissionType") == "network" ? TipoCommissione.Rete
            : Testo(s, "commissionType") == "direct" ? TipoCommissione.Diretta
            : manuale ? TipoCommissione.Manuale : TipoCommissione.Diretta;
        var stato = NomiCommissioni.DaVecchioPortale(r.Obbligatorio("status")) ?? throw new FormatException($"stato commissione sconosciuto ({r.Testo("status")}).");
        return Domain.Vendite.Commissione.Importata(r.Guid("id"), r.GuidFacoltativo("sale_id"), r.Guid("beneficiary_id"), r.GuidFacoltativo("payout_rule_id"),
            r.Decimale("amount"), r.Testo("currency") ?? "EUR", stato, tipo, manuale, r.Testo("reason"), s is null ? null : Dettaglio(s.Value, tipo),
            Guid.TryParse(Testo(s, "reversalOf"), out var storno) ? storno : null, Testo(s, "reversalReference"),
            r.DataFacoltativa("paid_at"), r.Testo("payment_reference"), r.Testo("payment_notes"), r.DataFacoltativa("deleted_at"),
            r.Data("created_at"), r.Data("updated_at"));
    }

    /// <summary>Il <c>rule_snapshot</c> del vecchio motore come <see cref="DettaglioCalcolo"/>.</summary>
    internal static DettaglioCalcolo Dettaglio(JsonElement s, TipoCommissione tipo)
    {
        var fase = FaseDa(Testo(s, "paymentPhase"));
        var tipoCalcolo = Testo(s, "calculationType") switch
        {
            "fixed" => TipoCalcolo.Fisso,
            "percentage" => TipoCalcolo.Percentuale,
            "product" => TipoCalcolo.PerProdotto,
            _ => (TipoCalcolo?)null,
        };
        var origine = Testo(s, "customerOrigin") switch { "lead" => OrigineCliente.Lead, "direct" => OrigineCliente.Diretto, _ => (OrigineCliente?)null };
        var fonte = tipo == TipoCommissione.Rete && Guid.TryParse(Testo(s, "sourceCollaboratorId"), out var f) ? f : (Guid?)null;
        var righe = Elenco(s, "productBreakdown").Select(b => new RigaCalcolo(Intero(b, "wooProductId") ?? 0, Intero(b, "wooVariationId"),
            Testo(b, "productName") ?? "", Intero(b, "quantity") ?? 1, Numero(b, "unitAmount") ?? 0,
            Testo(b, "valueMode") == "percentage" ? ModoValore.Percentuale : ModoValore.Fisso, Numero(b, "configuredValue") ?? 0,
            FaseDa(Testo(b, "paymentPhase")), Testo(b, "periodSource") ?? "", Testo(b, "startedAt"), Testo(b, "periodAt"), Testo(b, "billing"),
            Numero(b, "billingMonths"))).ToList();
        var valore = tipoCalcolo switch
        {
            TipoCalcolo.Fisso => fase == FaseCommissione.Rinnovo ? Numero(s, "renewalValue") ?? Numero(s, "amount") : Numero(s, "amount"),
            TipoCalcolo.Percentuale => fase == FaseCommissione.Rinnovo ? Numero(s, "renewalValue") ?? Numero(s, "percentage") : Numero(s, "percentage"),
            _ => null,
        };
        return new DettaglioCalcolo(Testo(s, "name"), tipoCalcolo, fase, origine, fonte, righe, valore, Numero(s, "originalCommissionAmount"),
            Numero(s, "refundRatio"), Testo(s, "refundReference") ?? Testo(s, "reversalReference"));
    }

    private static FaseCommissione FaseDa(string? fase) => fase switch
    {
        "renewal" => FaseCommissione.Rinnovo,
        "mixed" => FaseCommissione.Mista,
        "adjustment" => FaseCommissione.Rettifica,
        _ => FaseCommissione.Iniziale,
    };

    // ---------------------------------------------------------------- Lead, materiali, registro

    public static Segnalazione Segnalazione(RigaCsv r)
    {
        var stato = NomiLead.DaVecchioPortale(r.Obbligatorio("status")) ?? throw new FormatException($"stato lead sconosciuto ({r.Testo("status")}).");
        var dati = new DatiSegnalazione(r.Obbligatorio("first_name"), r.Obbligatorio("last_name"), r.Obbligatorio("email"), r.Testo("phone"),
            r.Testo("company"), r.Testo("vat_number"), r.Obbligatorio("service"), r.Testo("notes"));
        return Domain.Lead.Segnalazione.Importata(r.Guid("id"), r.Guid("collaborator_id"), r.GuidFacoltativo("coupon_id"), dati, stato,
            r.Testo("admin_notes"), r.Data("created_at"), r.Data("updated_at"));
    }

    public static Materiale Materiale(RigaCsv r, Func<string, string?> fileMateriale)
    {
        var visibilita = r.Obbligatorio("visibility") switch
        {
            "all" => VisibilitaMateriale.Tutti,
            "partner" => VisibilitaMateriale.Partner,
            "affiliate" => VisibilitaMateriale.Affiliati,
            "influencer" => VisibilitaMateriale.Influencer,
            "selected" => VisibilitaMateriale.Selezionati,
            var v => throw new FormatException($"visibilità sconosciuta ({v})."),
        };
        var destinatari = Stringhe(r.Json("collaborator_ids")).Select(x => Guid.TryParse(x, out var g) ? g : throw new FormatException("destinatario non valido.")).ToList();
        var dati = new DatiMateriale(r.Obbligatorio("title"), r.Obbligatorio("category"), r.Testo("version"), r.Testo("description"), visibilita,
            destinatari, r.Booleano("is_active"));
        FileMateriale? file = null;
        if (r.Testo("file_key") is { } k)
        {
            var chiave = fileMateriale(k) ?? throw new FormatException($"il file del materiale ({k}) non è tra i file esportati.");
            file = new FileMateriale(chiave, r.Obbligatorio("original_filename"), r.Testo("mime_type") ?? "application/octet-stream", r.InteroFacoltativo("size_bytes") ?? 0);
        }
        return Domain.Materiali.Materiale.Importato(r.Guid("id"), dati, file, file is null ? r.Testo("external_url") : null, r.DataFacoltativa("deleted_at"),
            r.Data("created_at"), r.Data("updated_at"));
    }

    public static VoceRegistro Voce(RigaCsv r, IReadOnlyDictionary<string, string> emailUtenti)
    {
        var autore = r.Testo("actor_user_id");
        return VoceRegistro.Importata(r.Guid("id"), r.Data("created_at"), autore, autore is null ? null : emailUtenti.GetValueOrDefault(autore),
            r.Obbligatorio("action"), r.Obbligatorio("entity_type"), r.Testo("entity_id"), r.Json("before")?.GetRawText(), r.Json("after")?.GetRawText(),
            r.Testo("ip_address"));
    }

    // ---------------------------------------------------------------- Campagne

    public static Campagna Campagna(RigaCsv r) =>
        Domain.Campagne.Campagna.Importata(r.Guid("id"), r.Guid("partner_id"), r.Obbligatorio("name"), Configurazione(r.Json("config")),
            r.Booleano("is_active"), r.DataFacoltativa("deleted_at"), r.Intero("revision"), r.Data("created_at"), r.Data("updated_at"));

    internal static ConfigurazioneCampagna Configurazione(JsonElement? c)
    {
        var prove = Proprieta(c, "trialProducts");
        return ConfigurazioneCampagna.Crea(Intero(prove, "forfettario") ?? 0, Intero(prove, "semplificato") ?? 0, Intero(prove, "ordinario") ?? 0,
            Intero(c, "openingProductId") ?? 0, Interi(c, "annualProductIds"));
    }

    public static ConsegnaCodici Consegna(RigaCsv r, List<string> avvisi)
    {
        var nome = r.Obbligatorio("name").Trim();
        if (nome.Length > ConsegnaCodici.LunghezzaNome)
        {
            avvisi.Add($"consegna {r.Testo("id")}: nome accorciato a {ConsegnaCodici.LunghezzaNome} caratteri.");
            nome = nome[..ConsegnaCodici.LunghezzaNome];
        }
        var ripartizione = new Dictionary<PianoRevolut, int>();
        if (r.Json("allocation") is { ValueKind: JsonValueKind.Object } a)
            foreach (var p in a.EnumerateObject())
                ripartizione[PianiRevolut.PianoDa(p.Name) ?? throw new FormatException($"piano Revolut sconosciuto ({p.Name}).")] = Intero(a, p.Name) ?? 0;
        return new ConsegnaCodici(r.Guid("id"), r.Guid("campaign_id"), nome, ripartizione, r.DataFacoltativa("expires_at"), r.Data("created_at"));
    }

    public static LottoCodici Lotto(RigaCsv r)
    {
        var piano = r.Testo("revolut_plan") is { } p ? PianiRevolut.PianoDa(p) ?? throw new FormatException($"piano Revolut sconosciuto ({p}).") : (PianoRevolut?)null;
        var fascia = PianiRevolut.FasciaDa(r.Obbligatorio("tier")) ?? throw new FormatException($"fascia sconosciuta ({r.Testo("tier")}).");
        var sincronizzazione = r.Obbligatorio("sync_status") switch
        {
            "synced" => StatoSincronizzazioneLotto.Sincronizzato,
            "error" => StatoSincronizzazioneLotto.Errore,
            _ => StatoSincronizzazioneLotto.DaSincronizzare,
        };
        return LottoCodici.Importato(r.Guid("id"), r.Guid("campaign_id"), r.GuidFacoltativo("delivery_id"), fascia, piano, r.Testo("name") ?? "",
            r.Intero("quantity"), r.DataFacoltativa("expires_at"), r.Booleano("is_active"), r.DataFacoltativa("deleted_at"), r.Intero("revision"),
            sincronizzazione, r.DataFacoltativa("last_synced_at"), r.Data("created_at"), r.Data("updated_at"));
    }

    /// <summary>Il codice in chiaro (<c>raw_code</c>) si cifra subito con <paramref name="cifra"/>; WooCommerce ne conosce solo l'impronta.</summary>
    public static CodiceCampagna Codice(RigaCsv r, Func<string, string> cifra, List<string> avvisi)
    {
        var impronta = r.Obbligatorio("digest").Trim().ToLowerInvariant();
        string? protetto = null;
        if (r.Testo("raw_code") is { Length: > 0 } testo)
        {
            if (CodiciCampagna.Impronta(testo) != impronta) throw new FormatException("il codice in chiaro non corrisponde alla sua impronta.");
            protetto = cifra(testo.Trim().ToUpperInvariant());
        }
        else avvisi.Add($"codice {r.Testo("label")}: senza testo in chiaro, si recupera dal CSV del lotto.");
        var fascia = r.Testo("tier") is { } t ? PianiRevolut.FasciaDa(t) ?? throw new FormatException($"fascia sconosciuta ({t}).") : (FasciaBeneficio?)null;
        var foto = r.Json("snapshot");
        return CodiceCampagna.Importato(r.Guid("id"), r.Guid("batch_id"), impronta, r.Obbligatorio("label"), protetto, fascia,
            r.DataFacoltativa("expires_at"), r.Booleano("expires_override"), r.Testo("note") ?? "", r.Booleano("is_active"), r.DataFacoltativa("deleted_at"),
            r.Intero("revision"), foto is { ValueKind: JsonValueKind.Object } f ? UtilizzoCodice.Da(f) : UtilizzoCodice.Vuoto,
            r.Data("created_at"), r.Data("updated_at"));
    }

    public static OperazioneCampagna Operazione(RigaCsv r)
    {
        var ambito = r.Obbligatorio("scope") switch
        {
            "campaign" => AmbitoCampagna.Campagna,
            "batch" => AmbitoCampagna.Lotto,
            "code" => AmbitoCampagna.Codice,
            var s => throw new FormatException($"ambito sconosciuto ({s})."),
        };
        var azione = r.Obbligatorio("action") switch
        {
            "edit" => AzioneCampagna.Modifica,
            "enable" => AzioneCampagna.Attiva,
            "disable" => AzioneCampagna.Disattiva,
            "delete" => AzioneCampagna.Elimina,
            "restore" => AzioneCampagna.Ripristina,
            var a => throw new FormatException($"azione sconosciuta ({a})."),
        };
        var stato = r.Obbligatorio("status") switch
        {
            "pending" => StatoOperazione.InAttesa,
            "done" => StatoOperazione.Completata,
            "failed" => StatoOperazione.Fallita,
            var s => throw new FormatException($"stato operazione sconosciuto ({s})."),
        };
        var p = r.Json("payload");
        var scade = Proprieta(p, "expiresAt");
        var eliminata = Proprieta(p, "deletedAt");
        var valori = new Modifica(Intero(p, "revision") ?? 0,
            Nome: ambito == AmbitoCampagna.Codice ? null : Testo(p, "name"),
            Nota: ambito == AmbitoCampagna.Codice ? Testo(p, "note") : null,
            Configurazione: Proprieta(p, "config") is { ValueKind: JsonValueKind.Object } c ? Configurazione(c) : null,
            CambiaScadenza: scade is not null, ScadeIl: Istante(Testo(p, "expiresAt")),
            ScadenzaPersonalizzata: Proprieta(p, "expiresOverride") is { } o ? o.ValueKind == JsonValueKind.True : null,
            Attivo: Proprieta(p, "isActive") is { } att ? att.ValueKind == JsonValueKind.True : null,
            CambiaEliminazione: eliminata is not null, EliminatoIl: Istante(Testo(p, "deletedAt")));
        return OperazioneCampagna.Importata(r.Guid("id"), r.Guid("campaign_id"), r.Guid("entity_id"), ambito, azione, valori, stato,
            r.Testo("last_error"), r.Data("created_at"), r.Data("updated_at"));
    }

    // ---------------------------------------------------------------- File privati

    /// <summary>
    /// Chiave dell'archivio per un file del vecchio portale (<c>contracts/…</c>, <c>materials/…</c>): stessa base nella
    /// cartella italiana, se rispetta le regole delle chiavi; altrimenti un nome nuovo.
    /// </summary>
    public static string ChiaveArchivio(string chiaveVecchia)
    {
        var parti = chiaveVecchia.Split('/', 2);
        if (parti.Length != 2) throw new FormatException($"chiave di file non valida ({chiaveVecchia}).");
        var cartella = parti[0] switch
        {
            "contracts" => "contratti",
            "materials" => "materiali",
            var c => throw new FormatException($"cartella di file sconosciuta ({c})."),
        };
        var nome = parti[1];
        var estensione = Path.GetExtension(nome).ToLowerInvariant();
        var baseNome = Path.GetFileNameWithoutExtension(nome);
        return NomeValido().IsMatch(baseNome) && EstensioneValida().IsMatch(estensione)
            ? $"{cartella}/{baseNome}{estensione}"
            : $"{cartella}/{Guid.NewGuid():N}{(EstensioneValida().IsMatch(estensione) ? estensione : ".pdf")}";
    }

    [GeneratedRegex("^[A-Za-z0-9-]{1,100}$")]
    private static partial Regex NomeValido();

    [GeneratedRegex(@"^\.(pdf|p7m|png|jpg|jpeg|webp|doc|docx|xls|xlsx|ppt|pptx|zip)$")]
    private static partial Regex EstensioneValida();

    // ---------------------------------------------------------------- Lettura del JSON

    private static Piattaforma PiattaformaDa(string p) => p switch
    {
        "woocommerce" => Piattaforma.WooCommerce,
        "stripe" => Piattaforma.Stripe,
        _ => throw new FormatException($"piattaforma sconosciuta ({p})."),
    };

    internal static JsonElement? Proprieta(JsonElement? e, string nome) =>
        e is { ValueKind: JsonValueKind.Object } o && o.TryGetProperty(nome, out var v) && v.ValueKind != JsonValueKind.Null ? v : null;

    internal static string? Testo(JsonElement? e, string nome) => Proprieta(e, nome) is { } v
        ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), JsonValueKind.True => "true", JsonValueKind.False => "false", _ => null }
        : null;

    /// <summary>Numero scritto come numero o come testo (<c>"12.50"</c>, come gli importi del vecchio portale).</summary>
    internal static decimal? Numero(JsonElement? e, string nome) =>
        decimal.TryParse(Testo(e, nome), NumberStyles.Number | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out var n) ? n : null;

    internal static int? Intero(JsonElement? e, string nome) =>
        Numero(e, nome) is { } n && n == Math.Truncate(n) && n is >= int.MinValue and <= int.MaxValue ? (int)n : null;

    private static bool Vero(JsonElement? e, string nome) => Testo(e, nome) is "true" or "1";

    private static IEnumerable<JsonElement> Elenco(JsonElement? e, string nome) =>
        Proprieta(e, nome) is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().ToList() : [];

    private static List<string> Stringhe(JsonElement? e) =>
        e is { ValueKind: JsonValueKind.Array } a ? a.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList() : [];

    private static List<int> Interi(JsonElement? e, string nome) =>
        Elenco(e, nome).Select(x => x.ValueKind == JsonValueKind.Number && x.TryGetInt32(out var n) ? n
            : x.ValueKind == JsonValueKind.String && int.TryParse(x.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var s) ? s
            : throw new FormatException($"\"{nome}\": id prodotto non valido.")).Where(n => n > 0).Distinct().ToList();

    private static Dictionary<int, decimal> Percentuali(JsonElement? e, string nome)
    {
        var risultato = new Dictionary<int, decimal>();
        if (Proprieta(e, nome) is { ValueKind: JsonValueKind.Object } o)
            foreach (var p in o.EnumerateObject())
                if (int.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0 && Numero(o, p.Name) is { } v and > 0)
                    risultato[id] = Math.Round(v, 2);
        return risultato;
    }

    private static DateTime? Istante(string? t) => t is null ? null : RigaCsv.Istante(t);
}
