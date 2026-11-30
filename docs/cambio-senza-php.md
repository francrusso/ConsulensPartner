# Il giorno del cambio: niente PHP nostro (fase 10f)

Guida per spegnere i plugin PHP nostri e il CCM e lasciare che il portale faccia tutto con le API (`docs/senza-php.md`),
e per tornare indietro se qualcosa va storto. Si fa **dopo il passaggio al nuovo portale** (fase 9), in un momento di
poco traffico sul negozio. Servono un amministratore di WordPress e un amministratore del portale; il cambio vero e
proprio dura meno di un'ora.

## Cosa cambia

| Prima | Dopo |
|---|---|
| Consulens Portal Connector 0.4.6, Consulens Partner Campaigns 0.6.16 e il vecchio CCM (`consulens-collab-manager`) attivi | Disattivati. Resta solo il plugin nostro `consulens-sconti-prodotto` (1.1.0) |
| Il CCM calcola gli sconti dei coupon partner dai suoi meta `_ccm_*` | WooCommerce applica i campi nativi del coupon, scritti dal portale; il plugin minimo fa gli sconti per prodotto nello stesso codice |
| Codici Revolut: coupon "virtuali" del plugin campagne | Ogni codice è un coupon nativo monouso creato dal portale (`Campagne:Modalita` = `Nativa`) |
| Questionario della landing: shortcode o widget Elementor del plugin | Una riga di script del portale in un widget HTML di Elementor |
| Webhook creati e filtrati dal connettore | Gli stessi webhook, ripresi dal portale; arrivano tutti gli ordini e il portale tiene solo quelli che lo riguardano |
| Tag "Revolut" su ActiveCampaign e su AutomateWoo dal plugin | Solo su ActiveCampaign, dal portale (quello di AutomateWoo non serve più) |

## Prima del cambio

Da fare con calma, nei giorni precedenti.

**Bloccanti.** Senza questi il cambio non si fa:

1. **Plugin minimo alla versione 1.1.0**, quella che fa anche gli sconti dei rinnovi. Attribuzioni e decorrenze degli
   abbonamenti, che oggi aggiunge il connettore, le calcola il portale. La 10c è verificata sul codice di Subscriptions
   9.3.0 e con i test del plugin, non su un negozio con Subscriptions: per questo i primi rinnovi dopo il cambio vanno
   controllati (vedi "Nei giorni dopo").
2. **Il nuovo portale è in produzione** (fase 9), a un indirizzo pubblico HTTPS. Dietro un proxy deve ricevere
   l'indirizzo vero dei visitatori (header inoltrati, fase 8), altrimenti il limite di richieste del questionario
   vale per tutti insieme.
3. **Funzioni del CCM.** Form lead e dashboard dei collaboratori sono quelli del portale, non del CCM nel negozio
   (risposta dell'utente, 30/11/2026); il motore commissioni del CCM è un doppione. Restavano i **link di
   tracciamento** `consulens.online/go/<slug>/`, che il CCM serviva nel negozio: ora li fa il portale
   (`<portale>/l/<slug>`, vedi sotto e `docs/senza-php.md`), e i vecchi si reindirizzano al passo 6.

**Configurazione del portale.** Si imposta prima, ma la modalità delle campagne resta `Plugin`:

| Impostazione | Valore |
|---|---|
| `WooCommerce:SegretoWebhook` | il segreto dei webhook, almeno 16 caratteri |
| `WooCommerce:IndirizzoWebhook` | `https://<indirizzo del portale>/api/webhooks/woocommerce` |
| `ActiveCampaign:Url`, `ActiveCampaign:Chiave` | l'account ActiveCampaign, per il tag "Revolut" |
| `Questionario:Origini` | il sito della landing, es. `["https://consulens.online"]` (se manca vale il sito del negozio) |
| `App:UrlPubblico` | l'indirizzo pubblico del portale: link delle email, link di tracciamento, webhook, script della landing |
| `Link:Destinazioni` | dove portano i link di tracciamento, es. `{"home": "https://consulens.online/", "prezzi": "https://consulens.online/prezzi/"}` (se manca: home e /prezzi/ del negozio) |

**Link di tracciamento.** Nella scheda di ogni collaboratore con uno slug, il riquadro "Link di tracciamento" mostra i
nuovi link; se il collaboratore ha più coupon per i clienti, lì si sceglie il "coupon del link" (con un solo coupon si
usa quello). Un ordine arrivato dal link senza coupon vale come quel coupon. L'attribuzione degli ordini di WooCommerce
(WooCommerce → Impostazioni → Avanzate → Funzionalità, "Attribuzione degli ordini") deve essere attiva.

**Codici Revolut.** In **Campagne**, in ogni campagna, nessun lotto deve mostrare "N senza testo". Per i vecchi lotti
il portale aveva solo l'impronta dei codici. Un codice senza testo non può diventare un coupon nativo, quindi chi l'ha
ricevuto non riuscirebbe più a usarlo. Si risolve con «Recupera codici da CSV», usando il CSV scaricato quando il lotto
è stato creato. Nei giorni intorno al cambio non si creano lotti nuovi, perché in caso di ritorno indietro i codici da
10 caratteri il plugin non li accetta.

**Coupon partner.** In **Coupon**, con il filtro "senza proprietario", ci sono i coupon che il portale non governa.
Dopo il cambio WooCommerce applica solo i loro campi nativi e lo sconto calcolato dal CCM sparisce. Per ciascuno o si
assegna un proprietario nel portale, che così lo governa, o si accetta che diventi un coupon normale di WooCommerce.

**Plugin minimo.** Si comprime in zip la cartella `wordpress/consulens-sconti-prodotto` e la si carica in WordPress
(Plugin → Aggiungi nuovo → Carica plugin). Poi la si **attiva**: finché il connettore è attivo non fa nulla, quindi si
può attivare in anticipo.

**Prova generale.** Sul negozio di prova (`strumenti/negozio-prova`), con la stessa versione del portale che andrà in
produzione, si ripetono i passi del giorno del cambio.

## Il giorno del cambio

In quest'ordine:

1. **Backup**: il database completo di WordPress e quello del portale. Annota l'ora.
2. **Portale in modalità nativa**: `Campagne:Modalita` = `Nativa`, poi si riavvia il portale. Da qui al passo 6 il
   plugin campagne resta attivo ma il portale non gli parla più: sono pochi minuti.
3. **Codici Revolut come coupon nativi**: in **Campagne**, in ogni campagna, «Sincronizza» su ogni lotto, compresi
   quelli disattivati. I codici già usati col plugin nascono scaduti, così non valgono una seconda volta; quelli di
   lotti o codici disattivati nascono scaduti anche loro. Alla fine tutti i lotti devono essere "Sincronizzato".
4. **Coupon partner**: in **Coupon**, «Riscrivi tutti su WooCommerce». I campi nativi di WooCommerce tornano a
   rispecchiare il portale e i coupon disattivati restano scaduti. Il messaggio non deve riportare errori; se ne
   riporta, si ripete.
5. **Plugin minimo**: in WordPress, controllare che "Consulens Sconti per Prodotto" sia attivo.
6. **Spegnere i plugin**: in WordPress → Plugin, **disattivare** (non eliminare) Consulens Partner Campaigns, Consulens
   Portal Connector e il CCM. Disattivandoli i loro dati restano: è ciò che permette di tornare indietro. Subito dopo,
   i vecchi link `consulens.online/go/…`, che non serve più il CCM, si mandano al portale con due righe nel file
   `.htaccess` del negozio (SiteGround → Gestione file), prima delle regole di WordPress, oppure con il plugin
   Redirection:

   ```apache
   RewriteEngine On
   RewriteRule ^go/([a-z0-9-]+)/?$ https://collaborazioni.consulens.online/l/$1 [R=302,L]
   RewriteRule ^go/([a-z0-9-]+)/([a-z0-9_-]+)/?$ https://collaborazioni.consulens.online/l/$1/$2 [R=302,L]
   ```
7. **Webhook**: nel portale, Integrazioni → «Verifica le connessioni» → «Crea o riattiva i webhook». Il portale
   riprende i webhook del connettore, che riconosce dal nome "Consulens Portal - …", e crea quelli che mancano. Nella
   tabella devono risultare 5 webhook "Attivo" con l'indirizzo giusto.
8. **Landing**: nella pagina Revolut, in Elementor, si sostituisce il vecchio questionario con un widget HTML che
   contiene la riga presa da Campagne → "Questionario della landing". In `data-assistenza` va la pagina di contatto.
   Poi si pubblica.
9. **Verifiche subito**, senza inviare ordini:
   - nella landing, con un codice non ancora usato: si risponde al questionario, si arriva al checkout con la prova e
     il totale a 0 €, poi si svuota il carrello (il codice non si consuma);
   - con un prodotto e un coupon partner nel carrello lo sconto è quello del portale;
   - con il coupon che ha sconti diversi per prodotto, gli sconti sono quelli per prodotto (es. 15% e 50%);
   - un codice già usato prima del cambio viene rifiutato;
   - un vecchio link `consulens.online/go/<slug>/` porta al negozio passando dal portale, con `utm_campaign=<slug>`
     nell'indirizzo, e nella scheda del collaboratore il clic risulta contato.
10. **Al primo ordine vero**: in Integrazioni l'evento arriva e viene elaborato, oppure scartato se non riguarda il
    portale; nessun evento in errore.

**Nei giorni dopo**:
- in Integrazioni, controllare che non ci siano eventi in errore, vendite da riprovare o webhook "Disattivato da
  WooCommerce";
- in Campagne → Codici, controllare i tag "Revolut" rimasti in attesa;
- confrontare le commissioni dei primi rinnovi;
- in WooCommerce → Ordini, la colonna "Origine" degli ordini arrivati da un link mostra "Utm: consulens-partner"; nel
  portale quelle vendite hanno "dal link di tracciamento";
- controllare i primi rinnovi con un coupon partner: nel primo anno lo sconto della prima annualità; dall'anniversario
  quello dei rinnovi o il prezzo pieno; sull'ordine il campo `_consulens_period_at`. Un rinnovo con più coupon resta
  com'è e lo segnala il log "consulens-sconti-prodotto" di WooCommerce.

**Dopo qualche settimana senza problemi** si eliminano i tre plugin disattivati. È l'ultimo passo: dopo, per tornare
indietro bisognerebbe reinstallarli.

## Ritorno indietro

Se dopo il cambio qualcosa di grave non si risolve in fretta, per esempio il checkout bloccato o sconti sbagliati:

1. **Riattivare i plugin**: in WordPress, il CCM, Consulens Portal Connector e Consulens Partner Campaigns. Ritrovano i
   loro dati intatti.
2. **Disattivare il plugin minimo**: con il connettore attivo non fa già nulla, ma così non restano dubbi.
3. **Togliere i coupon Revolut nativi**: in WooCommerce → Marketing → Codici promozionali si cerca `rev-`, si
   selezionano tutti e si spostano nel cestino. Così al checkout torna a valere solo il plugin campagne. I coupon
   partner restano: sono gli stessi di prima.
4. **Portale in modalità Plugin**: `Campagne:Modalita` = `Plugin`, poi si riavvia il portale.
5. **Landing**: rimettere il vecchio widget o shortcode del questionario. Togliere dal `.htaccess` le due righe dei
   vecchi link `/go/`: li serve di nuovo il CCM.
6. **Webhook**: si possono lasciare come sono. Sono gli stessi webhook del connettore (stessi numeri), che li filtra
   di nuovo appena è attivo.
7. **Verifiche**: un codice da 6 caratteri arriva al checkout a 0 € e un coupon partner fa lo sconto giusto.

Cosa resta in sospeso tornando indietro:

- **Codici creati durante il periodo nativo.** Sono da 10 caratteri e il plugin non li accetta: per chi li ha già
  ricevuti servono lotti nuovi da 6.
- **Prove e conversioni del periodo nativo.** Il portale le ha, il plugin no. In modalità Plugin, «Aggiorna utilizzi»
  rilegge dal plugin e le **sovrascriverebbe**: sui lotti usati in quel periodo non va premuto, oppure prima si
  esportano i codici.
- **Tag "Revolut".** Quelli già assegnati su ActiveCampaign restano.
