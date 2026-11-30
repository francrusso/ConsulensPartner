# Fase 10: quasi niente PHP nostro

Decisione del 30/11/2026: nel negozio non resta **nessun codice PHP scritto da noi**. Il motivo della migrazione sono le
vulnerabilità del PHP: restano solo WordPress, WooCommerce e WooCommerce Subscriptions, mantenuti dai loro sviluppatori,
e tutto il resto lo fa ConsulensPartner (.NET) tramite le API REST di WooCommerce. Sostituisce il "plugin ridotto"
previsto all'inizio (decisione 2).

**Unica eccezione, scelta dall'utente il 30/11/2026:** il plugin `wordpress/consulens-sconti-prodotto`, perché un
coupon partner deve restare un codice unico con sconti diversi per prodotto e per rinnovo, e WooCommerce con Subscriptions
da solo non lo permette. All'inizio faceva solo lo sconto per prodotto al checkout (54 righe); lo stesso giorno, letto il
codice di Subscriptions 9.3.0 (vedi sotto), l'utente ha scelto di allargarlo agli abbonamenti (164 righe): tiene il
coupon partner nei pagamenti ricorrenti e, a ogni rinnovo, applica lo sconto della prima annualità o dei rinnovi scritto
dal portale. Vedi `wordpress/README.md`.

## Il limite

Finché il negozio è WooCommerce, quello che succede **durante** il checkout (validare un coupon, calcolare uno sconto,
prenotare un codice) lo può fare solo WordPress. Il portale quindi non agisce nel checkout: prepara prima, con le API,
coupon e abbonamenti in modo che WooCommerce faccia da solo la cosa giusta, e dopo legge gli ordini e corregge.

## Cosa diventa cosa

| Oggi (PHP nostro) | Senza PHP |
|---|---|
| Coupon del portale validati e scontati dal connector | Coupon **nativi** di WooCommerce creati e aggiornati dal portale (percentuale o importo fisso, prodotti inclusi ed esclusi, scadenza, utilizzi massimi). Niente meta `_consulens_*` né `_ccm_*`. |
| Sconti diversi per prodotto nello stesso coupon | Non possibili con i coupon nativi (un solo sconto per coupon). È 1 coupon su 41, di segnalazione, con il 15% o il 50% su 37 prodotti e validità anche sui rinnovi. **Vincolo dell'utente (30/11/2026): deve restare un solo codice con sconti diversi per prodotto e per rinnovo.** I rinnovi li corregge il portale via API; lo sconto al checkout lo fa il plugin nostro minimo `wordpress/consulens-sconti-prodotto` (scelto dall'utente il 30/11/2026), che legge la policy già scritta dal portale. Verificato nel negozio di prova: 15% su 300 € + 50% su 120 € = 105 € con un solo codice. |
| Policy dell'abbonamento: sconto della prima annualità, poi rinnovi | Il plugin minimo (scelta del 30/11/2026). Dal codice di Subscriptions 9.3.0: un coupon normale (percentuale o importo) sconta i prodotti singoli ma, sugli abbonamenti, solo il primo pagamento, perché Subscriptions lo toglie dai pagamenti ricorrenti (`remove_coupons`); un coupon "ricorrente" sconta tutti i pagamenti, anche limitato a N pagamenti, ma non i prodotti singoli, e N è uno per coupon (12 per un mensile, 1 per un annuale); le API degli abbonamenti non permettono di togliere o cambiare il coupon (`coupon_lines` non è gestito in aggiornamento). Quindi il plugin tiene il coupon partner nei pagamenti ricorrenti (`wcs_bypass_coupon_removal`), lo fa accettare quando si ricalcola un abbonamento (`woocommerce_subscriptions_validate_coupon_type`) e, quando nasce un rinnovo (`wcs_renewal_order_created`), riscrive lo sconto con la fase (prima annualità o rinnovi, dall'anniversario dell'inizio) e annota `_consulens_period_at`. Esempio: piano da 30 €/mese con il 10% solo il primo anno → 27 € per 12 mesi, poi 30 €. |
| `_consulens_period_at` e decorrenze aggiunte agli ordini | Calcolate dal portale con le API degli abbonamenti (`AbbonamentiWoo`, 10c): le stesse regole del connettore per attribuzioni (collegamento manuale sull'abbonamento, altrimenti coupon partner del primo ordine) e decorrenze; il periodo di un rinnovo è la scadenza del calendario dell'abbonamento (inizio + n periodi) più vicina alla creazione dell'ordine, oppure `_consulens_period_at` se il connettore l'aveva annotato. |
| Filtro dei webhook (solo ordini affiliati) | I webhook, creati dal portale, mandano **tutti** gli ordini: il portale scarta subito quelli senza coupon partner né attribuzione, senza conservarne il contenuto. |
| Codici Revolut: tabella locale con le sole impronte, coupon virtuale, prenotazione atomica, limite ai tentativi | Ogni codice è un **coupon nativo** monouso (100% sui prodotti di prova, un utilizzo, scadenza) creato dal portale. Il testo del codice è visibile nell'admin di WooCommerce e non c'è il blocco dei tentativi: i codici nuovi hanno **10 caratteri casuali** dopo la lettera del piano (circa 2⁵⁰ combinazioni). |
| Avvio e fine della prova, piano acquistato dopo | Il portale li ricava dagli ordini (webhook): ordine con il codice → prova avviata, con la durata del regime; piano acquistato dallo stesso cliente dopo la prova → conversione. |
| Link `?revolut_code=` dalla landing | Il questionario del portale (decisione 8): la landing incorpora `/js/questionario-revolut.js` (la riga da incollare in Elementor è nella pagina Campagne), che chiede al portale quale prova spetta (`POST /api/questionario-revolut`, solo dalle origini della landing e 30 richieste ogni 15 minuti per indirizzo), poi con le Store API mette la prova nel carrello, applica il codice e porta al checkout. Stesse domande, messaggi e classi CSS dello shortcode; `?revolut_code=` precompila il codice. |
| Richiesta "Apertura Partita IVA" o "Cambio commercialista" sull'ordine | La tiene il portale sul codice (risposta del questionario) e la scrive come nota dell'ordine di prova la prima volta che lo vede. |
| Abbonamento di prova a costo zero e scadenza via WP-Cron | Prodotti di prova semplici o abbonamenti nativi; la scadenza la segue il portale. |
| Tag ActiveCampaign "Revolut" | Portale, che ha già ActiveCampaign: quando dagli ordini vede una prova confermata (pagata, avviata, non rimborsata) chiede il tag una volta per codice, e se ActiveCampaign non risponde riprova dopo 2, 4, 8… minuti fino a un giorno (`TagClientiRevolut`). Il tag cliente "Revolut" di AutomateWoo che il plugin metteva anche nel negozio (tassonomia `user_tag` di WordPress) non serve più (decisione dell'utente, 30/11/2026): basta quello di ActiveCampaign. |
| Creazione dei webhook | Portale, con `POST /wc/v3/webhooks` intestati all'utente della chiave API. |
| Credito apertura (decisione 7), questionario in WordPress, coda eventi, rotte di diagnostica, bundle | Eliminati. |
| Link di tracciamento del CCM (`consulens.online/go/<slug>/`: contava i clic e reindirizzava) | Portale (scelta dell'utente, 30/11/2026): `<portale>/l/<slug>` e `/l/<slug>/<destinazione>` contano i clic (per giorno, senza dati di chi clicca) e portano al negozio con `utm_source=consulens-partner`, `utm_medium=link`, `utm_campaign=<slug>`. L'attribuzione degli ordini nativa di WooCommerce li salva sull'ordine (`_wc_order_attribution_utm_*`, verificato nel negozio di prova: ordine #47); un ordine così, **senza coupon partner, vale come il coupon del collaboratore** (scelta dell'utente: retrocessione diretta e di rete come con il codice; un coupon nell'ordine vince sul link), anche per i rinnovi dell'abbonamento. Il coupon è quello scelto nella scheda del collaboratore, o il suo unico coupon per i clienti; se non si può decidere l'evento resta in errore finché lo staff lo sceglie. I vecchi link si reindirizzano al portale con `.htaccess` (`docs/cambio-senza-php.md`). Se il negozio chiede il consenso ai cookie con la WP Consent API, chi lo rifiuta non viene attribuito (il clic resta contato). |
| CCM (vecchio plugin coupon) | Disattivato. Form lead e dashboard dei collaboratori sono del portale. |

## Il giorno del cambio

Passo per passo, con il ritorno indietro: `docs/cambio-senza-php.md`. In breve, si fa dopo il passaggio, come previsto per il plugin ridotto: prima il portale pubblica i coupon nativi e i codici, poi si
disattivano i due plugin nostri e il CCM. I codici Revolut già distribuiti (da 6 caratteri) diventano coupon nativi con lo
stesso testo; i nuovi lotti nascono da 10. Ritorno indietro: si riattivano i plugin vecchi, che trovano i loro dati intatti.

## Verifiche sul negozio di prova (30/11/2026)

Negozio locale in `strumenti/negozio-prova` (WordPress Playground, WooCommerce senza Subscriptions). Esiti di `verifica.py`:

| Verifica | Esito |
|---|---|
| Il portale crea via API un codice Revolut come coupon nativo (100% sulle tre prove, un utilizzo, scadenza) | ok |
| Un cliente, con le Store API come farà lo script della landing, mette la prova nel carrello, applica il codice e ordina a 0 € | ok |
| Un secondo cliente non può riusare lo stesso codice; un codice inesistente è rifiutato | ok |
| Un codice Revolut non vale sui piani a pagamento | ok |
| Coupon partner nativo: 10% solo sui prodotti inclusi (30 € su un piano da 300 €, niente sull'apertura esclusa) | ok |
| Il portale crea il webhook degli ordini via API | ok |
| Consegna del webhook al portale | ok con il portale su `127.0.0.1:8080` (stesso host del negozio, porta ammessa da WordPress); sulle altre porte WordPress la blocca |
| Un solo codice con sconti per prodotto (plugin `consulens-sconti-prodotto`): 45 € sul piano al 15%, 60 € sulla dichiarazione al 50%, nulla sull'apertura fuori policy; senza plugin sarebbero 210 € | ok |
| Coupon creato **dal portale** (copia del database locale collegata al negozio di prova): pubblicato con prodotti inclusi e policy, al checkout 45 € + 60 € e nulla sull'apertura. La pubblicazione attuale dei coupon va già bene: nessuna modifica al portale, a parte l'HTTP ammesso solo per un negozio sul computer stesso | ok |
| Codici Revolut gestiti **dal portale in modalità nativa** (`Campagne:Modalita` = `Nativa`): il lotto diventa 3 coupon monouso da 10 caratteri, un cliente usa un codice e ordina la prova a 0 €, il portale legge la prova dagli ordini (regime forfettario, 6 mesi), disattivare il lotto fa scadere i coupon e riattivarlo li riapre | ok |
| Scadenza dei coupon: `date_expires_gmt` è in sola lettura e `null` non toglie una scadenza; si scrive `date_expires` con l'ora UTC esplicita e il testo vuoto per toglierla (corretto anche nei coupon partner, che riattivati restavano scaduti) | ok |
| Webhook creati **dal portale** (fase 10d): dalla pagina Integrazioni 4 creati e quello che aveva creato il connettore ("Consulens Portal - order.created") ripreso con indirizzo e segreto del portale; tutti e 5 attivi | ok |
| Filtro degli ordini nel portale: un ordine senza coupon partner né codice arriva ed è scartato senza salvarlo (anche i `coupon.created` dei codici Revolut creati dal portale); la prova con il codice e il piano comprato dopo si salvano | ok |
| Dai webhook, senza premere nulla: prova avviata (forfettario, 6 mesi), tag "Revolut" chiesto (in attesa: nella prova ActiveCampaign non era configurato) e conversione con il piano; gli eventi elaborati non conservano il contenuto | ok |
| Questionario nella landing (pagina del negozio di prova con lo script, nel browser): codice precompilato dal link e tolto dall'indirizzo; "Voglio aprire Partita IVA" + forfettario → "6 mesi di Regime Forfettario + Apertura Partita IVA" dal portale (CORS); «Attiva prova gratuita» porta al checkout con la prova e il codice, totale 0 €; ordine #45 → il portale avvia la prova con la richiesta "Apertura Partita IVA" e la scrive come nota dell'ordine; il codice usato viene poi rifiutato | ok |
| Abbonamenti e rinnovi | non verificabile nel negozio di prova (Subscriptions non disponibile): verificati sul codice di Subscriptions 9.3.0 e con i test del plugin; il checkout per prodotto con il plugin 1.1.0 è stato riprovato qui (45 € + 60 €, nulla sull'apertura) |

Da notare: WooCommerce salva i codici in minuscolo (il portale li confronta senza distinguere maiuscole e minuscole) e
in Italia il checkout vuole la provincia.

## Sotto-fasi

| Sotto-fase | Contenuto |
|---|---|
| 10a **(in parte fatta il 30/11/2026)** | Negozio di prova (WordPress, WooCommerce, WooCommerce Subscriptions) per verificare i comportamenti nativi: tipi di coupon, abbonamenti, carrelli misti, Store API dalla landing. Fatto senza Subscriptions (vedi le verifiche sopra); mancano abbonamenti e rinnovi |
| 10b **(fatta il 30/11/2026)** | Coupon partner nativi pubblicati dal portale (la pubblicazione attuale funziona così com'è), e scelta per il coupon con sconti per prodotto (plugin minimo) |
| 10c **(fatta il 30/11/2026)** | Attribuzioni e decorrenze degli abbonamenti calcolate dal portale (`AbbonamentiWoo`, prima di ogni ordine che entra nel motore, se il connettore non le ha già aggiunte); il filtro all'ingresso tiene i rinnovi; sconti della prima annualità e dei rinnovi nel plugin minimo, con il periodo annotato sui rinnovi. Verificata sul codice di Subscriptions 9.3.0 (API, coupon, rinnovi, calendario) e con test del plugin su un WooCommerce finto (`node wordpress/test/esegui.mjs`); non su un negozio con Subscriptions: i primi rinnovi dopo il cambio vanno controllati |
| 10d **(fatta il 30/11/2026)** | Webhook creati dal portale (`WebhookWooCommerce`, pagina Integrazioni), filtro degli ordini all'arrivo (`FiltroWebhookWoo`), prove e conversioni dai webhook e tag ActiveCampaign "Revolut" (`TagClientiRevolut`). I rinnovi con attribuzione manuale non portano più l'attribuzione nell'ordine (la aggiungeva il connettore): li sistema la 10c leggendo l'abbonamento |
| 10e **(fatta il 30/11/2026)** | Codici Revolut come coupon nativi (10 caratteri), prove e conversioni dagli ordini: `Campagne:Modalita` = `Nativa`, `CampagneNative`. Questionario nella landing: `QuestionarioController`, `ServizioCampagne.QuestionarioAsync`, `wwwroot/js/questionario-revolut.js`. In produzione, dietro un proxy, il limite per indirizzo vuole gli header inoltrati (fase 8) |
| 10f **(fatta il 30/11/2026)** | Guida al cambio e al ritorno indietro: `docs/cambio-senza-php.md`. Con lei: i codici già usati col plugin nascono come coupon nativi scaduti (altrimenti varrebbero una seconda volta), i lotti segnalano i codici senza testo, e in Coupon «Riscrivi tutti su WooCommerce» rimette i campi nativi dei coupon partner prima di spegnere i plugin |
