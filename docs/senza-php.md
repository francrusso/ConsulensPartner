# Fase 10: quasi niente PHP nostro

Decisione del 30/11/2026: nel negozio non resta **nessun codice PHP scritto da noi**. Il motivo della migrazione sono le
vulnerabilità del PHP: restano solo WordPress, WooCommerce e WooCommerce Subscriptions, mantenuti dai loro sviluppatori,
e tutto il resto lo fa ConsulensPartner (.NET) tramite le API REST di WooCommerce. Sostituisce il "plugin ridotto"
previsto all'inizio (decisione 2).

**Unica eccezione, scelta dall'utente il 30/11/2026:** il plugin `wordpress/consulens-sconti-prodotto` (54 righe),
che fa solo lo sconto diverso per prodotto in un solo codice al checkout, perché quel coupon deve restare un codice unico
e WooCommerce da solo non lo permette. Vedi `wordpress/README.md`.

## Il limite

Finché il negozio è WooCommerce, quello che succede **durante** il checkout (validare un coupon, calcolare uno sconto,
prenotare un codice) lo può fare solo WordPress. Il portale quindi non agisce nel checkout: prepara prima, con le API,
coupon e abbonamenti in modo che WooCommerce faccia da solo la cosa giusta, e dopo legge gli ordini e corregge.

## Cosa diventa cosa

| Oggi (PHP nostro) | Senza PHP |
|---|---|
| Coupon del portale validati e scontati dal connector | Coupon **nativi** di WooCommerce creati e aggiornati dal portale (percentuale o importo fisso, prodotti inclusi ed esclusi, scadenza, utilizzi massimi). Niente meta `_consulens_*` né `_ccm_*`. |
| Sconti diversi per prodotto nello stesso coupon | Non possibili con i coupon nativi (un solo sconto per coupon). È 1 coupon su 41, di segnalazione, con il 15% o il 50% su 37 prodotti e validità anche sui rinnovi. **Vincolo dell'utente (30/11/2026): deve restare un solo codice con sconti diversi per prodotto e per rinnovo.** I rinnovi li corregge il portale via API; lo sconto al checkout lo fa il plugin nostro minimo `wordpress/consulens-sconti-prodotto` (scelto dall'utente il 30/11/2026), che legge la policy già scritta dal portale. Verificato nel negozio di prova: 15% su 300 € + 50% su 120 € = 105 € con un solo codice. |
| Policy dell'abbonamento: sconto della prima annualità, poi rinnovi | Coupon ricorrente di WooCommerce Subscriptions per gli abbonamenti; il portale, con un lavoro giornaliero, corregge via API il totale ricorrente dell'abbonamento prima del primo rinnovo dopo l'anniversario (sconto dei rinnovi o prezzo pieno). Oggi 2 coupon valgono anche sui rinnovi, con lo stesso sconto: per loro non c'è nulla da correggere. **Da verificare su un negozio di prova** il comportamento dei tipi di coupon di WooCommerce Subscriptions con carrelli misti. |
| `_consulens_period_at` e decorrenze aggiunte agli ordini | Calcolate dal portale con le API degli abbonamenti (inizio, periodicità, data dell'ordine di rinnovo). |
| Filtro dei webhook (solo ordini affiliati) | I webhook, creati dal portale, mandano **tutti** gli ordini: il portale scarta subito quelli senza coupon partner né attribuzione, senza conservarne il contenuto. |
| Codici Revolut: tabella locale con le sole impronte, coupon virtuale, prenotazione atomica, limite ai tentativi | Ogni codice è un **coupon nativo** monouso (100% sui prodotti di prova, un utilizzo, scadenza) creato dal portale. Il testo del codice è visibile nell'admin di WooCommerce e non c'è il blocco dei tentativi: i codici nuovi hanno **10 caratteri casuali** dopo la lettera del piano (circa 2⁵⁰ combinazioni). |
| Avvio e fine della prova, piano acquistato dopo | Il portale li ricava dagli ordini (webhook): ordine con il codice → prova avviata, con la durata del regime; piano acquistato dallo stesso cliente dopo la prova → conversione. |
| Link `?revolut_code=` dalla landing | Il questionario del portale (decisione 8), che gira sulla landing del negozio, mette nel carrello la prova e applica il codice con le Store API di WooCommerce, poi porta al checkout. |
| Abbonamento di prova a costo zero e scadenza via WP-Cron | Prodotti di prova semplici o abbonamenti nativi; la scadenza la segue il portale. |
| Tag ActiveCampaign "Revolut" | Portale, che ha già ActiveCampaign. |
| Creazione dei webhook | Portale, con `POST /wc/v3/webhooks` intestati all'utente della chiave API. |
| Credito apertura (decisione 7), questionario in WordPress, coda eventi, rotte di diagnostica, bundle | Eliminati. |
| CCM (vecchio plugin coupon) | Disattivato. |

## Il giorno del cambio

Si fa dopo il passaggio, come previsto per il plugin ridotto: prima il portale pubblica i coupon nativi e i codici, poi si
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
| Consegna del webhook al portale | non verificabile in locale: WordPress non consegna a indirizzi privati né a porte non standard; va provata con il portale su un indirizzo pubblico HTTPS |
| Un solo codice con sconti per prodotto (plugin `consulens-sconti-prodotto`): 45 € sul piano al 15%, 60 € sulla dichiarazione al 50%, nulla sull'apertura fuori policy; senza plugin sarebbero 210 € | ok |
| Abbonamenti e rinnovi | in attesa dello .zip di WooCommerce Subscriptions |

Da notare: WooCommerce salva i codici in minuscolo (il portale li confronta senza distinguere maiuscole e minuscole) e
in Italia il checkout vuole la provincia.

## Sotto-fasi

| Sotto-fase | Contenuto |
|---|---|
| 10a **(in parte fatta il 30/11/2026)** | Negozio di prova (WordPress, WooCommerce, WooCommerce Subscriptions) per verificare i comportamenti nativi: tipi di coupon, abbonamenti, carrelli misti, Store API dalla landing. Fatto senza Subscriptions (vedi le verifiche sopra); mancano abbonamenti e rinnovi |
| 10b | Coupon partner nativi pubblicati dal portale, e scelta per il coupon con sconti per prodotto |
| 10c | Rinnovi: lavoro giornaliero che corregge gli abbonamenti dopo l'anniversario, decorrenze calcolate dal portale |
| 10d | Webhook creati dal portale, filtro degli ordini lato portale, tag ActiveCampaign |
| 10e | Codici Revolut come coupon nativi (10 caratteri), prove e conversioni dagli ordini, questionario nella landing |
| 10f | Guida al cambio e al ritorno indietro |
