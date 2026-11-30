# Codice di Consulens nel negozio WordPress

Un solo plugin, deciso il 30/11/2026 (`docs/senza-php.md`): tutto il resto lo fa ConsulensPartner con le API di
WooCommerce.

## `consulens-sconti-prodotto` (1.1.0)

Un coupon partner resta **un solo codice** con sconti diversi per prodotto e per rinnovo, cosa che WooCommerce con
Subscriptions da solo non permette. Il plugin legge la policy che il portale scrive sul coupon (meta
`_consulens_coupon_policy`, schema 1) e fa tre cose:

- **Al checkout**, nel modo "product", sconta ogni riga con la percentuale del suo prodotto o della sua variante; un
  prodotto senza percentuale non ha sconto. Nel modo con sconto unico lo calcola WooCommerce. Il coupon nativo deve
  avere i prodotti della policy tra quelli inclusi e, come importo, la percentuale più alta.
- **Sui pagamenti ricorrenti** calcolati al checkout tiene il coupon partner, che Subscriptions altrimenti toglierebbe
  perché non è di tipo "ricorrente". L'abbonamento nasce così con lo sconto della prima annualità su tutti i pagamenti
  del primo anno. Lo fa anche accettare quando si ricalcola un abbonamento in amministrazione.
- **A ogni rinnovo** creato da Subscriptions annota il periodo pagato (`_consulens_period_at`, che il portale usa per
  le commissioni) e riscrive lo sconto con la fase giusta. Fino all'anniversario dell'inizio vale lo sconto della
  prima annualità; dall'anniversario vale lo sconto dei rinnovi, o il prezzo pieno se il coupon vale solo il primo
  anno, e da lì anche l'abbonamento passa ai prezzi dei rinnovi. Un importo fisso si divide sulle righe in proporzione.
  Un rinnovo con più coupon resta com'è e finisce nel log "consulens-sconti-prodotto" di WooCommerce.

Esempio: piano da 30 €/mese con il 10% solo il primo anno → 27 € per 12 mesi, poi 30 €. Con "anche dopo" al 5% →
27 € per 12 mesi, poi 28,50 €.

Finché è attivo il vecchio Consulens Portal Connector il plugin non fa nulla, per non scontare due volte.

Limiti noti:
- un rinnovo anticipato pagato dal carrello non passa dal filtro dei rinnovi;
- la parte sugli abbonamenti è verificata sul codice di Subscriptions 9.3.0 e con i test, non su un negozio con
  Subscriptions: i primi rinnovi dopo il cambio vanno controllati (`docs/cambio-senza-php.md`).

**Test**, senza PHP installato (usa il PHP in WebAssembly di `strumenti/negozio-prova`, dopo `npm install` lì):
`node wordpress/test/esegui.mjs`. Controlla la sintassi con PHP 7.4 ed esegue i test su un WooCommerce finto.
Nel negozio locale, dove il plugin è già montato: `python3 verifica.py sconto_per_prodotto`.

**Installazione** nel negozio vero: si comprime la cartella `consulens-sconti-prodotto` in uno .zip e la si carica da
Plugin → Aggiungi nuovo → Carica plugin.
