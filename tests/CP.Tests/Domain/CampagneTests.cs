using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CP.Domain.Campagne;
using CP.Domain.Common;

namespace CP.Tests.Domain;

/// <summary>Codici, configurazione, consegne e coda delle modifiche delle campagne (casi di <c>tests/partner-campaigns*.ts</c> e <c>revolut-*</c>).</summary>
public sealed class CampagneTests
{
    private static readonly DateTime Adesso = new(2026, 11, 30, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void I_codici_hanno_il_prefisso_del_piano_e_6_caratteri_senza_simboli_ambigui()
    {
        var codici = CodiciCampagna.Genera(PianoRevolut.Plus, 500, _ => false, 6);
        Assert.Equal(500, codici.Select(c => c.Codice).Distinct().Count());
        Assert.All(codici, c =>
        {
            Assert.Matches("^REV-L[A-HJ-NP-Z2-9]{6}$", c.Codice);
            Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(c.Codice))), c.Impronta);
            Assert.Equal($"{c.Codice[..5]}…{c.Codice[^3..]}", c.Etichetta);
        });
        Assert.Matches("^REV-U[A-HJ-NP-Z2-9]{7}$", Assert.Single(CodiciCampagna.Genera(PianoRevolut.Ultra, 1, _ => false, 7)).Codice);
        Assert.Equal(CodiciCampagna.Impronta("REV-SABCDEF"), CodiciCampagna.Impronta("  rev-sabcdef "));
        Assert.Throws<DomainException>(() => CodiciCampagna.Genera(PianoRevolut.Plus, 501, _ => false, 6));
        // Coupon nativi (fase 10): 10 caratteri; oltre 12 no.
        Assert.Matches("^REV-M[A-HJ-NP-Z2-9]{10}$", Assert.Single(CodiciCampagna.Genera(PianoRevolut.Metal, 1, _ => false, 10)).Codice);
        Assert.True(CodiciCampagna.Valido("REV-SABCDEFGHJK"));
        Assert.Throws<DomainException>(() => CodiciCampagna.Genera(PianoRevolut.Plus, 1, _ => false, 13));
    }

    [Fact]
    public void Un_codice_gia_usato_in_un_altro_lotto_non_si_rigenera()
    {
        var occupati = new HashSet<string>();
        var primi = CodiciCampagna.Genera(PianoRevolut.Standard, 50, _ => false, 6);
        occupati.UnionWith(primi.Select(c => c.Impronta));
        var secondi = CodiciCampagna.Genera(PianoRevolut.Standard, 50, occupati.Contains, 6);
        Assert.Empty(secondi.Select(c => c.Impronta).Intersect(occupati));
    }

    [Fact]
    public void Il_recupero_da_CSV_vale_solo_se_tutti_i_codici_sono_del_lotto()
    {
        var lotto = CodiciCampagna.Genera(PianoRevolut.Premium, 3, _ => false, 6).Select(c => (Id: Guid.NewGuid(), c.Impronta, c.Codice)).ToList();
        var csv = "﻿codice\r\n" + string.Join("\r\n", lotto.Select(c => $"\"{c.Codice.ToLowerInvariant()}\"")) + "\r\n";
        var abbinati = CodiciCampagna.Abbina(csv, lotto.Select(c => (c.Id, c.Impronta)).ToList());
        Assert.Equal(lotto.Select(c => (c.Id, c.Codice)).OrderBy(x => x.Id), abbinati.OrderBy(x => x.Id));

        // Anche il CSV della consegna (piano, codice).
        var consegna = "\"Revolut plan\",\"Revolut code\"\r\n" + string.Join("\r\n", lotto.Select(c => $"\"Premium\",\"{c.Codice}\""));
        Assert.Equal(3, CodiciCampagna.Abbina(consegna, lotto.Select(c => (c.Id, c.Impronta)).ToList()).Count);

        var estraneo = CodiciCampagna.Genera(PianoRevolut.Premium, 1, _ => false, 6)[0].Codice;
        Assert.Contains("non appartengono", Assert.Throws<DomainException>(() => CodiciCampagna.Abbina(csv + estraneo, lotto.Select(c => (c.Id, c.Impronta)).ToList())).Message);
        Assert.Contains("non valido", Assert.Throws<DomainException>(() => CodiciCampagna.Abbina("=HYPERLINK()", lotto.Select(c => (c.Id, c.Impronta)).ToList())).Message);
        Assert.True(CodiciCampagna.Valido("REV-B-" + new string('A', 32)));
        Assert.True(CodiciCampagna.Valido("ABCDEFGH23"));
    }

    [Fact]
    public void La_configurazione_vuole_tre_prove_distinte_l_apertura_e_almeno_un_piano()
    {
        var c = ConfigurazioneCampagna.Crea(43109, 43110, 43111, 43112, [6641, 34129]);
        Assert.Equal(43112, c.ProdottoApertura);
        Assert.Throws<DomainException>(() => ConfigurazioneCampagna.Crea(43109, 43109, 43111, 43112, [6641]));
        Assert.Throws<DomainException>(() => ConfigurazioneCampagna.Crea(43109, 43110, 43111, 43112, []));
        Assert.Throws<DomainException>(() => ConfigurazioneCampagna.Crea(43109, 43110, 43111, 43112, [43110]));
        Assert.Throws<DomainException>(() => ConfigurazioneCampagna.Crea(0, 43110, 43111, 43112, [6641]));
    }

    [Fact]
    public void Una_consegna_si_divide_in_blocchi_da_500_per_piano_nell_ordine_dei_piani()
    {
        var consegna = new ConsegnaCodici(Guid.NewGuid(), Guid.NewGuid(), "Novembre",
            new Dictionary<PianoRevolut, int> { [PianoRevolut.Premium] = 300, [PianoRevolut.Standard] = 1200 }, null, Adesso);
        Assert.Equal(1500, consegna.Totale);
        var generati = new Dictionary<PianoRevolut, int>();
        var blocchi = new List<(PianoRevolut, int)>();
        while (consegna.ProssimoBlocco(generati) is { } b)
        {
            blocchi.Add(b);
            generati[b.Piano] = generati.GetValueOrDefault(b.Piano) + b.Quantita;
        }
        Assert.Equal([(PianoRevolut.Standard, 500), (PianoRevolut.Standard, 500), (PianoRevolut.Standard, 200), (PianoRevolut.Premium, 300)], blocchi);
        Assert.Throws<DomainException>(() => consegna.ProssimoBlocco(new Dictionary<PianoRevolut, int> { [PianoRevolut.Premium] = 301 }));
        Assert.Throws<DomainException>(() => ConsegnaCodici.Valida(new Dictionary<PianoRevolut, int> { [PianoRevolut.Plus] = 0 }));
        Assert.Throws<DomainException>(() => ConsegnaCodici.Valida(new Dictionary<PianoRevolut, int> { [PianoRevolut.Plus] = -1, [PianoRevolut.Metal] = 5 }));
        Assert.True(consegna.Uguale(consegna.CampagnaId, " Novembre ", new Dictionary<PianoRevolut, int> { [PianoRevolut.Standard] = 1200, [PianoRevolut.Premium] = 300 }, null));
    }

    [Fact]
    public void Le_modifiche_preparano_la_revisione_successiva_e_valgono_solo_quando_applicate()
    {
        var campagna = new Campagna(Guid.NewGuid(), "Revolut", ConfigurazioneCampagna.Predefinita, Adesso);
        var disattiva = campagna.PreparaModifica(AzioneCampagna.Disattiva, null, Adesso);
        Assert.Equal((1, false), (disattiva.Revisione, disattiva.Attivo));
        Assert.True(campagna.Attivo); // non ancora confermata da WooCommerce
        campagna.Applica(disattiva, Adesso);
        Assert.Equal((1, false), (campagna.Revisione, campagna.Attivo));

        var elimina = campagna.PreparaModifica(AzioneCampagna.Elimina, null, Adesso);
        campagna.Applica(elimina, Adesso);
        Assert.True(campagna.Eliminato);
        Assert.Throws<DomainException>(() => campagna.PreparaModifica(AzioneCampagna.Attiva, null, Adesso));
        Assert.Throws<DomainException>(() => campagna.PreparaModifica(AzioneCampagna.Modifica, new DatiModifica(Nome: "X"), Adesso));
        campagna.Applica(campagna.PreparaModifica(AzioneCampagna.Ripristina, null, Adesso), Adesso);
        Assert.Equal((false, false, 3), (campagna.Eliminato, campagna.Attivo, campagna.Revisione)); // ripristinata ma disattivata
    }

    [Fact]
    public void La_fascia_la_decide_il_piano_e_di_un_codice_usato_cambia_solo_la_nota()
    {
        // La fascia serve solo al plugin 0.6.16: si ricava dal piano e non si modifica (decisione 7).
        var lotto = new LottoCodici(Guid.NewGuid(), null, PianoRevolut.Metal, 10, "Metal", null, Adesso);
        Assert.Equal(FasciaBeneficio.Premium, lotto.Fascia);
        var m = lotto.PreparaModifica(AzioneCampagna.Modifica, new DatiModifica(Nome: "Metal bis", ScadeIl: Adesso.AddDays(30)), Adesso);
        Assert.Equal(("Metal bis", true), (m.Nome, m.CambiaScadenza));

        var usato = new CodiceCampagna(lotto.Id, "x", "REV-M…ABC", "protetto", Adesso);
        usato.AggiornaUtilizzo(UtilizzoCodice.Vuoto with { OrdineProvaId = 501 }, Adesso);
        var solaNota = usato.PreparaModifica(AzioneCampagna.Modifica, new DatiModifica(Nota: "chiamato", CambiaScadenza: true, ScadeIl: Adesso), Adesso);
        Assert.Equal(("chiamato", false), (solaNota.Nota, solaNota.CambiaScadenza));
    }

    [Fact]
    public void Lo_stato_di_un_codice_segue_le_regole_del_vecchio_portale()
    {
        UtilizzoCodice U(string json) => UtilizzoCodice.Da(JsonDocument.Parse(json).RootElement);
        Assert.Equal("Disponibile", U("{}").Stato(Adesso));
        Assert.Equal("Scaduto", U("""{"expiresAt":"2026-11-01 00:00:00"}""").Stato(Adesso));
        Assert.Equal("Richiesto", U("""{"trialOrderId":501}""").Stato(Adesso));
        Assert.Equal("Prova attivata", U("""{"trialOrderId":501,"trialStart":"2026-11-01 10:00:00","trialEnd":"2027-05-01 10:00:00"}""").Stato(Adesso));
        Assert.Equal("Prova terminata", U("""{"trialOrderId":501,"trialStart":"2026-01-01 10:00:00","trialEnd":"2026-07-01 10:00:00"}""").Stato(Adesso));
        Assert.Equal("Convertito", U("""{"trialOrderId":501,"annualPaid":true}""").Stato(Adesso));
        Assert.Equal("Rimborsato", U("""{"trialOrderId":501,"annualPaid":true,"trialOrderStatus":"refunded"}""").Stato(Adesso));
        Assert.Equal("Revocato", U("""{"revoked":true}""").Stato(Adesso));

        // I crediti che il plugin 0.6.16 riporta ancora si ignorano (decisione 7).
        var u = U("""{"trialOrderId":"501","trialOrderStatus":"processing","creditGrantedCents":5000,"creditUsedCents":1250.7,"customerEmail":"c@test.it"}""");
        Assert.Equal((501L, true, "c@test.it"), (u.OrdineProvaId, u.AcquistoConfermato, u.ClienteEmail));
        Assert.False(U("""{"trialOrderId":501,"trialOrderStatus":"pending"}""").AcquistoConfermato);
    }
}
