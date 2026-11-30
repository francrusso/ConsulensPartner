using System.Text;
using System.Net;
using System.Text.RegularExpressions;
using CP.Domain.Accessi;
using CP.Domain.Collaboratori;
using CP.Domain.Contratti;
using CP.Domain.Lead;
using CP.Domain.Materiali;
using CP.Infrastructure.Identity;
using CP.Web.Infrastruttura;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CP.Tests.Web;

/// <summary>Collaboratori e accesso partner, regole economiche, contratti con PDF, materiali e segnalazioni.</summary>
public sealed partial class AnagraficheWebTests : IDisposable
{
    private static readonly byte[] Pdf = "%PDF-1.7\n%prova\n"u8.ToArray();
    private static readonly byte[] Png = [0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3];
    private readonly AppFactory _app = new();

    public void Dispose() => _app.Dispose();

    [GeneratedRegex("id=\"linkInvito\" value=\"([^\"]+)\"")]
    private static partial Regex LinkAschermo();

    private async Task<HttpClient> Staff(params PermessoStaff[] permessi)
    {
        var email = $"staff{Guid.NewGuid():N}@test.it";
        await _app.CreaStaff(email, permessi);
        var c = _app.CreateClient();
        await c.Accedi(email);
        return c;
    }

    private Task<Collaboratore> Collaboratore(string nome = "Mario Rossi", IEnumerable<SezionePortale>? sezioni = null,
        TipoCollaboratore tipo = TipoCollaboratore.Partner) =>
        _app.ConDb(async db =>
        {
            var c = new Collaboratore(nome, $"{nome.Replace(" ", ".").ToLowerInvariant()}@test.it", tipo,
                sezioni ?? Enum.GetValues<SezionePortale>(), null, DateTime.UtcNow);
            db.Collaboratori.Add(c);
            await db.SaveChangesAsync();
            return c;
        });

    private Task<Guid> Regola() => _app.ConServizio<ServizioRegole, Guid>(async s =>
        (await s.CreaAsync(new("Partner 10%", CP.Domain.RegoleEconomiche.TipoCalcolo.Percentuale, 10, false, null, [], false, true))).Id);

    [Fact]
    public async Task Le_sezioni_richiedono_il_permesso_giusto()
    {
        var c = await Staff(PermessoStaff.Lead);
        foreach (var pagina in new[] { "/Collaboratori", "/Contratti", "/RegoleEconomiche", "/Materiali" })
        {
            var r = await c.GetAsync(pagina);
            Assert.Contains("/Account/AccessoNegato", r.RequestMessage!.RequestUri!.PathAndQuery);
        }
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/Segnalazioni")).StatusCode);
    }

    [Fact]
    public async Task Lo_staff_crea_il_collaboratore_e_il_suo_accesso_che_il_partner_attiva()
    {
        var staff = await Staff(PermessoStaff.Collaboratori);
        var r = await staff.InviaFormMultiplo("/Collaboratori/Nuovo", "/Collaboratori/Nuovo", [
            new("Nome", "Studio Verdi"), new("Email", "Info@StudioVerdi.it"), new("Tipo", "Affiliato"), new("Slug", "studio-verdi"),
            new("Sezioni", "Cruscotto"), new("Sezioni", "Materiali"),
        ]);
        var html = await r.Testo();
        Assert.Contains("Collaboratore Studio Verdi creato", html);
        var id = await _app.ConDb(db => db.Collaboratori.Where(c => c.Email == "info@studioverdi.it").Select(c => c.Id).SingleAsync());

        r = await staff.InviaForm($"/Collaboratori/Modifica/{id}", $"/Collaboratori/InvitaAccesso/{id}", new Dictionary<string, string>());
        var link = new Uri(WebUtility.HtmlDecode(LinkAschermo().Match(await r.Testo()).Groups[1].Value)).PathAndQuery;
        var partner = _app.CreateClient();
        var pagina = WebUtility.HtmlDecode(await partner.GetStringAsync(link));
        r = await partner.InviaForm(link, "/Account/ImpostaPassword", new()
        {
            ["Uid"] = Regex.Match(pagina, "name=\"Uid\" value=\"([^\"]+)\"").Groups[1].Value,
            ["Token"] = Regex.Match(pagina, "name=\"Token\" value=\"([^\"]+)\"").Groups[1].Value,
            ["Password"] = "Partner-Password-1!", ["Conferma"] = "Partner-Password-1!",
        });
        Assert.Contains("Buongiorno,", await r.Testo()); // il partner arriva al suo cruscotto
        var utente = await _app.ConDb(db => db.Users.SingleAsync(u => u.CollaboratoreId == id));
        Assert.Equal("info@studioverdi.it", utente.Email);
    }

    [Fact]
    public async Task Se_lo_staff_cambia_l_email_del_collaboratore_cambia_anche_quella_di_accesso()
    {
        var c = await Collaboratore();
        await _app.CreaPartner(c.Email, c.Id);
        var staff = await Staff(PermessoStaff.Collaboratori);
        await staff.InviaFormMultiplo($"/Collaboratori/Modifica/{c.Id}", $"/Collaboratori/Modifica/{c.Id}", [
            new("Nome", c.Nome), new("Email", "mario.nuova@test.it"), new("Tipo", "Partner"), new("Sezioni", "Cruscotto"),
        ]);
        await _app.CreateClient().Accedi("mario.nuova@test.it");
        var vecchia = await _app.CreateClient().Login(c.Email, AppFactory.PasswordTest);
        Assert.Contains("Email o password non corretti", await vecchia.Testo());
    }

    [Fact]
    public async Task Il_collaboratore_sospeso_non_entra_piu_nel_portale()
    {
        var c = await Collaboratore();
        await _app.CreaPartner(c.Email, c.Id);
        var staff = await Staff(PermessoStaff.Collaboratori);
        await staff.InviaForm($"/Collaboratori/Modifica/{c.Id}", $"/Collaboratori/Sospendi/{c.Id}", new Dictionary<string, string>());
        var r = await _app.CreateClient().Login(c.Email, AppFactory.PasswordTest);
        Assert.Contains("Il tuo accesso è disattivato", await r.Testo());
    }

    [Fact]
    public async Task Un_collaboratore_con_storico_non_si_elimina()
    {
        var c = await Collaboratore();
        var regola = await Regola();
        await _app.ConServizio<ServizioContratti, Contratto>(s => s.CreaAsync(c.Id,
            new("PART-2026-001", "Partnership", StatoContratto.FirmatoAttivo, regola, DateTime.UtcNow.Date.AddDays(-10).ToUniversalTime(), null,
                false, false, 12, ModalitaRinnovo.Approvazione, 60, null), null));
        var staff = await Staff(PermessoStaff.Collaboratori);
        var r = await staff.InviaForm($"/Collaboratori/Modifica/{c.Id}", $"/Collaboratori/Elimina/{c.Id}", new Dictionary<string, string>());
        Assert.Contains("1 contratto", await r.Testo());
        Assert.True(await _app.ConDb(db => db.Collaboratori.AnyAsync(x => x.Id == c.Id)));
    }

    [Fact]
    public async Task La_regola_per_prodotto_si_salva_dal_form_con_le_righe()
    {
        var staff = await Staff(PermessoStaff.Contratti);
        var r = await staff.InviaFormMultiplo("/RegoleEconomiche/Nuova", "/RegoleEconomiche/Nuova", [
            new("Nome", "Partner prodotti"), new("Tipo", "PerProdotto"), new("Attiva", "true"),
            new("Righe[0].ProdottoId", "43109"), new("Righe[0].NomeProdotto", "Regime forfettario"), new("Righe[0].Modo", "Fisso"),
            new("Righe[0].Fatturazione", "Manuale"), new("Righe[0].Diretto", "50,5"), new("Righe[0].Lead", "70"),
            new("Righe[0].ReteDiretto", "5"), new("Righe[0].ReteLead", "7"),
        ]);
        Assert.Contains("Regola Partner prodotti creata", await r.Testo());
        var regola = await _app.ConDb(db => db.RegoleEconomiche.SingleAsync());
        var riga = Assert.Single(regola.Righe);
        Assert.Equal((50.5m, 70m, 50.5m), (riga.Importi.Diretto, riga.Importi.Lead, riga.Importi.RinnovoDiretto));

        r = await staff.InviaFormMultiplo("/RegoleEconomiche/Nuova", "/RegoleEconomiche/Nuova", [
            new("Nome", "partner PRODOTTI"), new("Tipo", "Percentuale"), new("Valore", "10"), new("Attiva", "true"),
        ]);
        Assert.Contains("Esiste già una regola economica con questo nome", await r.Testo());
    }

    /// <summary>Un PDF firmato digitalmente in formato CAdES (.p7m), con un certificato di prova.</summary>
    internal static byte[] P7m(byte[] pdf)
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var richiesta = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Firma di prova", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        using var certificato = richiesta.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var busta = new System.Security.Cryptography.Pkcs.SignedCms(new System.Security.Cryptography.Pkcs.ContentInfo(pdf), detached: false);
        busta.ComputeSignature(new System.Security.Cryptography.Pkcs.CmsSigner(certificato));
        return busta.Encode();
    }

    [Fact]
    public void Un_p7m_si_riconosce_dal_PDF_firmato_che_contiene_anche_in_Base64()
    {
        var p7m = P7m(Pdf);
        Assert.Equal(Pdf, DocumentiFirmati.PdfDaP7m(p7m));
        var base64 = Encoding.ASCII.GetBytes($"-----BEGIN PKCS7-----\n{Convert.ToBase64String(p7m, Base64FormattingOptions.InsertLineBreaks)}\n-----END PKCS7-----\n");
        Assert.Equal(Pdf, DocumentiFirmati.PdfDaP7m(base64));
        Assert.Null(DocumentiFirmati.PdfDaP7m(Pdf));
        Assert.Null(DocumentiFirmati.PdfDaP7m(P7m("non sono un pdf"u8.ToArray())));
        Assert.Same(Pdf, DocumentiFirmati.PdfLeggibile(Pdf));
        Assert.Equal(Pdf, DocumentiFirmati.PdfLeggibile(p7m));
    }

    [Fact]
    public async Task Un_contratto_firmato_digitalmente_si_carica_e_si_scarica_come_p7m()
    {
        var mario = await Collaboratore("Mario Rossi");
        var regola = await Regola();
        var staff = await Staff(PermessoStaff.Contratti);
        var campi = new List<KeyValuePair<string, string>>
        {
            new("CollaboratoreId", mario.Id.ToString()), new("Numero", "part-2026-011"), new("Tipo", "Partnership"),
            new("Stato", "FirmatoAttivo"), new("RegolaEconomicaId", regola.ToString()), new("DecorrenzaIl", "2026-01-01"),
        };
        var r = await staff.InviaFormConFile("/Contratti/Nuovo", "/Contratti/Nuovo", [.. campi], "pdf", "contratto.pdf.p7m", "%PDF finto ma .p7m"u8.ToArray());
        Assert.Contains("non è un PDF firmato digitalmente valido", await r.Testo());

        var p7m = P7m(Pdf);
        r = await staff.InviaFormConFile("/Contratti/Nuovo", "/Contratti/Nuovo", [.. campi], "pdf", "contratto.pdf.p7m", p7m);
        Assert.Contains("Contratto PART-2026-011 creato", await r.Testo());
        var contratto = await _app.ConDb(db => db.Contratti.SingleAsync());
        Assert.EndsWith(".p7m", contratto.FileFirmato);
        var scheda = await (await staff.GetAsync($"/Contratti/Modifica/{contratto.Id}")).Testo();
        Assert.Contains("firmato digitalmente, .p7m", scheda);
        // La lettura con l'AI dura: il modulo mostra l'attesa e blocca i doppi invii.
        Assert.Contains("data-attesa=\"Lettura del contratto in corso", scheda);
        Assert.Contains("/js/attesa.js", scheda);

        var scaricato = await staff.GetAsync($"/Documenti/Contratto/{contratto.Id}");
        Assert.Equal(p7m, await scaricato.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/pkcs7-mime", scaricato.Content.Headers.ContentType!.MediaType);
        Assert.Contains("PART-2026-011-firmato.pdf.p7m", scaricato.Content.Headers.ContentDisposition!.ToString());
    }

    [Fact]
    public async Task Il_pdf_firmato_lo_scaricano_lo_staff_e_il_partner_del_contratto_con_la_sezione_contratti()
    {
        var mario = await Collaboratore("Mario Rossi");
        var anna = await Collaboratore("Anna Bianchi");
        var senzaSezione = await Collaboratore("Luca Neri", [SezionePortale.Cruscotto]);
        var regola = await Regola();
        var staff = await Staff(PermessoStaff.Contratti);

        var r = await staff.InviaFormConFile("/Contratti/Nuovo", "/Contratti/Nuovo", [
            new("CollaboratoreId", mario.Id.ToString()), new("Numero", "part-2026-010"), new("Tipo", "Partnership"),
            new("Stato", "FirmatoAttivo"), new("RegolaEconomicaId", regola.ToString()), new("DecorrenzaIl", "2026-01-01"),
        ], "pdf", "contratto.pdf", Pdf);
        Assert.Contains("Contratto PART-2026-010 creato", await r.Testo());
        var contratto = await _app.ConDb(db => db.Contratti.SingleAsync());
        Assert.StartsWith("contratti/", contratto.FileFirmato);

        var scaricato = await staff.GetAsync($"/Documenti/Contratto/{contratto.Id}");
        Assert.Equal(Pdf, await scaricato.Content.ReadAsByteArrayAsync());
        Assert.Contains("PART-2026-010-firmato.pdf", scaricato.Content.Headers.ContentDisposition!.ToString());

        async Task<HttpStatusCode> Partner(Collaboratore c)
        {
            await _app.CreaPartner(c.Email, c.Id);
            var client = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            await client.Accedi(c.Email);
            return (await client.GetAsync($"/Documenti/Contratto/{contratto.Id}")).StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await Partner(mario));
        Assert.Equal(HttpStatusCode.Redirect, await Partner(anna));          // non è il suo contratto: accesso negato
        Assert.Equal(HttpStatusCode.Redirect, await Partner(senzaSezione));  // sezione Contratti non abilitata (A9)
    }

    [Fact]
    public async Task Un_contratto_attivo_vuole_una_regola_e_non_si_sovrappone()
    {
        var mario = await Collaboratore();
        var regola = await Regola();
        var staff = await Staff(PermessoStaff.Contratti);
        List<KeyValuePair<string, string>> Campi(string numero, string? regolaId) => [
            new("CollaboratoreId", mario.Id.ToString()), new("Numero", numero), new("Tipo", "Partnership"),
            new("Stato", "FirmatoAttivo"), new("RegolaEconomicaId", regolaId ?? ""), new("DecorrenzaIl", "2026-01-01"),
        ];
        var r = await staff.InviaFormMultiplo("/Contratti/Nuovo", "/Contratti/Nuovo", Campi("PART-1", null));
        Assert.Contains("Associa una regola economica", await r.Testo());
        await staff.InviaFormMultiplo("/Contratti/Nuovo", "/Contratti/Nuovo", Campi("PART-1", regola.ToString()));
        r = await staff.InviaFormMultiplo("/Contratti/Nuovo", "/Contratti/Nuovo", Campi("PART-2", regola.ToString()));
        Assert.Contains("date sovrapposte", await r.Testo());
    }

    [Fact]
    public async Task Il_rinnovo_tacito_dei_contratti_scaduti_finisce_nel_registro()
    {
        var mario = await Collaboratore();
        var regola = await Regola();
        var oggi = DateTime.UtcNow.Date;
        var contratto = await _app.ConDb(async db =>
        {
            var c = new Contratto(mario.Id, new("PART-T", "Partnership", StatoContratto.FirmatoAttivo, regola,
                DateTime.SpecifyKind(oggi.AddYears(-1), DateTimeKind.Utc), DateTime.SpecifyKind(oggi.AddDays(-1), DateTimeKind.Utc),
                true, true, 12, ModalitaRinnovo.Automatico, 60, null), DateTime.UtcNow);
            db.Contratti.Add(c);
            await db.SaveChangesAsync();
            return c;
        });
        Assert.Equal(1, await _app.ConServizio<ServizioContratti, int>(s => s.RinnovaScadutiAsync()));
        var rinnovato = await _app.ConDb(db => db.Contratti.SingleAsync(c => c.Id == contratto.Id));
        Assert.True(rinnovato.ScadenzaIl > DateTime.UtcNow);
        Assert.True(await _app.ConDb(db => db.Registro.AnyAsync(v => v.Azione == "contratto.rinnovato_automaticamente" && v.OggettoId == contratto.Id.ToString())));
    }

    [Fact]
    public async Task Materiali_caricati_controllati_e_visibili_solo_ai_destinatari()
    {
        var mario = await Collaboratore("Mario Rossi");
        var anna = await Collaboratore("Anna Bianchi");
        var staff = await Staff(PermessoStaff.Materiali);

        var r = await staff.InviaFormConFile("/Materiali/Nuovo", "/Materiali/Nuovo", [
            new("Titolo", "Finto"), new("Categoria", "Loghi"), new("Visibilita", "Tutti"), new("Risorsa", "file"), new("Attivo", "true"),
        ], "file", "logo.png", Pdf);
        Assert.Contains("non corrisponde al formato", await r.Testo());

        r = await staff.InviaFormConFile("/Materiali/Nuovo", "/Materiali/Nuovo", [
            new("Titolo", "Logo"), new("Categoria", "Loghi"), new("Visibilita", "Selezionati"), new("Destinatari", mario.Id.ToString()),
            new("Risorsa", "file"), new("Attivo", "true"),
        ], "file", "logo.png", Png);
        Assert.Contains("Materiale Logo creato", await r.Testo());
        var m = await _app.ConDb(db => db.Materiali.SingleAsync());

        async Task<HttpStatusCode> Scarica(Collaboratore c)
        {
            await _app.CreaPartner(c.Email, c.Id);
            var client = _app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
            await client.Accedi(c.Email);
            return (await client.GetAsync($"/Documenti/Materiale/{m.Id}")).StatusCode;
        }
        Assert.Equal(HttpStatusCode.OK, await Scarica(mario));
        Assert.Equal(HttpStatusCode.Redirect, await Scarica(anna));

        await staff.InviaForm($"/Materiali/Modifica/{m.Id}", $"/Materiali/Elimina/{m.Id}", new Dictionary<string, string>());
        Assert.False(File.Exists(Path.Combine(_app.CartellaArchivio, m.File!.Chiave)));
    }

    [Fact]
    public async Task La_segnalazione_va_ad_ActiveCampaign_e_lo_staff_ne_segue_l_avanzamento()
    {
        var mario = await Collaboratore();
        var s = await _app.ConServizio<ServizioSegnalazioni, Segnalazione>(x => x.CreaAsync(mario,
            new DatiSegnalazione("Anna", "Bianchi", "anna@cliente.it", "333", "Acme", null, "Apertura partita IVA", null), consenso: true));
        Assert.Equal(StatoInvioLead.InAttesa, s.StatoInvio);

        await _app.Services.GetRequiredService<InvioSegnalazioni>().InviaAsync(s.Id, default);
        Assert.Equal("anna@cliente.it", Assert.Single(_app.ActiveCampaign.Inviati).Email);
        Assert.Equal(StatoInvioLead.Inviato, (await _app.ConDb(db => db.Segnalazioni.SingleAsync())).StatoInvio);

        var staff = await Staff(PermessoStaff.Lead);
        await staff.InviaForm($"/Segnalazioni/Dettaglio/{s.Id}", $"/Segnalazioni/Dettaglio/{s.Id}",
            new() { ["stato"] = "Qualificata", ["noteInterne"] = "Richiamare a gennaio" });
        var aggiornata = await _app.ConDb(db => db.Segnalazioni.SingleAsync());
        Assert.Equal((StatoLead.Qualificata, "Richiamare a gennaio"), (aggiornata.Stato, aggiornata.NoteInterne));
    }

    [Fact]
    public async Task Se_ActiveCampaign_fallisce_l_errore_resta_sulla_segnalazione_e_si_puo_riprovare()
    {
        var mario = await Collaboratore();
        _app.ActiveCampaign.Errore = "Tag leadCollaborazioni non trovato in ActiveCampaign.";
        var s = await _app.ConServizio<ServizioSegnalazioni, Segnalazione>(x => x.CreaAsync(mario,
            new DatiSegnalazione("Anna", "Bianchi", "anna@cliente.it", null, null, null, "Consulenza", null), consenso: true));
        var invio = _app.Services.GetRequiredService<InvioSegnalazioni>();
        await invio.InviaAsync(s.Id, default);
        var dopo = await _app.ConDb(db => db.Segnalazioni.SingleAsync());
        Assert.Equal((StatoInvioLead.NonRiuscito, "Tag leadCollaborazioni non trovato in ActiveCampaign."), (dopo.StatoInvio, dopo.ErroreInvio));

        _app.ActiveCampaign.Errore = null;
        var staff = await Staff(PermessoStaff.Lead);
        await staff.InviaForm($"/Segnalazioni/Dettaglio/{s.Id}", $"/Segnalazioni/Reinvia/{s.Id}", new Dictionary<string, string>());
        await invio.InviaAsync(s.Id, default);
        Assert.Equal(StatoInvioLead.Inviato, (await _app.ConDb(db => db.Segnalazioni.SingleAsync())).StatoInvio);
    }

    [Fact]
    public async Task Senza_la_sezione_lead_o_senza_consenso_la_segnalazione_non_parte()
    {
        var senzaLead = await Collaboratore("Luca Neri", [SezionePortale.Cruscotto]);
        var dati = new DatiSegnalazione("Anna", "Bianchi", "anna@cliente.it", null, null, null, "Consulenza", null);
        await Assert.ThrowsAsync<CP.Domain.Common.DomainException>(() =>
            _app.ConServizio<ServizioSegnalazioni, Segnalazione>(x => x.CreaAsync(senzaLead, dati, consenso: true)));
        var mario = await Collaboratore();
        await Assert.ThrowsAsync<CP.Domain.Common.DomainException>(() =>
            _app.ConServizio<ServizioSegnalazioni, Segnalazione>(x => x.CreaAsync(mario, dati, consenso: false)));
        Assert.Empty(_app.ErroriServer);
    }

    [Fact]
    public async Task Il_partner_che_conferma_una_nuova_email_aggiorna_anche_il_collaboratore()
    {
        _app.Email.Configurato = true;
        var c = await Collaboratore();
        await _app.CreaPartner(c.Email, c.Id);
        var partner = _app.CreateClient();
        await partner.Accedi(c.Email);
        await partner.InviaForm("/Account/Profilo", "/Account/CambiaEmail",
            new() { ["nuovaEmail"] = "mario.nuova@test.it", ["passwordEmail"] = AppFactory.PasswordTest });
        var email = _app.Email.Ultima("Conferma la nuova email di Consulens Partner");
        var link = new Uri(WebUtility.HtmlDecode(Regex.Match(email.Html, "href=\"(http[^\"]+)\"").Groups[1].Value)).PathAndQuery;
        await _app.CreateClient().GetStringAsync(link);
        Assert.Equal("mario.nuova@test.it", (await _app.ConDb(db => db.Collaboratori.SingleAsync(x => x.Id == c.Id))).Email);
    }
}
