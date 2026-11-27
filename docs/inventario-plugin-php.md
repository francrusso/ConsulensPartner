# Inventario dei plugin WordPress/WooCommerce

> Specifica di partenza per la parte PHP: cosa fanno oggi `woocommerce-connector` (0.4.6) e `woocommerce-partner-campaigns` (0.6.16), il protocollo con il portale e cosa può uscire da WordPress (stato del 27/11/2026). Il piano è in [piano-migrazione.md](piano-migrazione.md).

Fonti: i 7 file PHP e il README di `woocommerce-connector`, i 14 file PHP e il README di `woocommerce-partner-campaigns`, i documenti di `docs/` del vecchio repository e le parti del portale Node che implementano il protocollo.

**Percorsi.** Relativi alla radice del vecchio repository `portale-affiliazioni-consulens`. Abbreviazioni: `WC/` = `woocommerce-connector/` e `PC/` = `woocommerce-partner-campaigns/`.

**Requisiti.** Connector: WP 6.5+, PHP 7.4+, WooCommerce, WooCommerce Subscriptions. Partner Campaigns, in più: AutomateWoo (tassonomia `user_tag`), ActiveCampaign for WooCommerce, WooCommerce Product Bundles (bundle 43139/43148) e, se si usa il widget, Elementor. Partner Campaigns richiede il checkout classico: dichiara incompatibilità con i Blocks in `PC/consulens-partner-campaigns.php:33-38`.

**Plugin legacy.** Esiste un terzo plugin PHP, il vecchio CCM (`consulens-collab-manager`). Non è nel repo ma è attivo online e ha un proprio motore commissioni, dashboard, form Elementor e tracking link (`docs/woocommerce-connector.md:29-42`). Se è attivo, il nuovo motore sconti non si accende (`WC/checkout.php:8`, `WC/settings.php:54-55`). Va incluso nel piano di uscita da PHP.

---

## 1. Analisi file per file

### Plugin A — Consulens Portal Connector 0.4.6 (`WC/`)

**`WC/consulens-portal-connector.php`** (bootstrap)
- Include `policy.php` e `commission-period.php`. Include `settings.php` e `webhooks.php` se esistono, e `checkout.php` e `subscriptions.php` se esistono (righe 14-25).
- Hook: `plugins_loaded` (priorità 100) → `consulens_portal_register_checkout`; `rest_api_init`.
- REST (28-85):
  - `GET /wp-json/consulens-portal/v1/status` (`manage_woocommerce`): stato del motore (righe 29-42).
  - `GET /wp-json/consulens-portal/v1/coupons/(?P<id>\d+)/preview?product_id&variation_id&started_at&period_at` (`manage_woocommerce`): anteprima della policy, risponde solo per coupon con `_consulens_managed_by=portal` (righe 43-84).
- Nel portale nessuno chiama `preview`; `status` lo chiama solo `scripts/inspect-woo-migration.ts:39`.
- **Da verificare:** il namespace non inizia con `wc/`, quindi l'autenticazione Basic con le chiavi API WooCommerce probabilmente non vale e la chiamata riceve 401.
- Il commento alla riga 20 dice che il pacchetto live non contiene `checkout.php`. Non è vero: `scripts/package-production.mjs:53` mette nello ZIP tutta la cartella, e il vero blocco è l'opzione `mode`.

**`WC/policy.php`** (funzioni pure, nessun hook)
- `consulens_portal_read_coupon_policy` (2-12): legge il meta coupon `_consulens_coupon_policy` (JSON) e lo confronta con `_consulens_coupon_id`.
- `consulens_portal_validate_policy` (26-63) definisce lo schema v1:
  ```
  {version:1, couponId, discountType:'percent'|'fixed', mode:'global'|'product',
   initial:{amount, products:{"<id>":pct}},
   renewal:{enabled:bool, startsAfterMonths:12, amount, products},
   productIds:int[], excludedProductIds:int[]}
  ```
- `consulens_portal_preview_policy` (65-95): la fase è `initial` prima del primo anniversario e `renewal` dopo; il 29 febbraio diventa 28 (righe 75-80). La variante esplicita prevale sul prodotto padre.

**`WC/checkout.php`**
- `consulens_portal_checkout_status` (2-17) legge `consulens_portal_engine_mode`, la costante `CONSULENS_PORTAL_CHECKOUT_ENABLED` (valida solo in local/development/staging) e controlla se il CCM legacy è attivo.
- Filtri registrati solo se il motore è attivo (105-114):
  - `woocommerce_coupon_is_valid` (priorità 30) → `consulens_portal_validate_checkout_coupon` (36-76). Controlla che tipo, importo e ambito prodotti del coupon WooCommerce coincidano con la policy e che `_ccm_is_active` sia attivo.
  - `woocommerce_coupon_get_discount_amount` (30) → sconto per prodotto o variante (78-103).
  - `woocommerce_checkout_subscription_created`, `woocommerce_subscription_date_updated`, `wcs_renewal_order_created` (110-112).

**`WC/subscriptions.php`**
- `consulens_portal_validate_subscription_cart` (12-33) rifiuta: trial, sign-up fee, pagamenti sincronizzati, switch/resubscribe, più coupon insieme, frequenze diverse da 1 mese, 3 mesi, 1 anno.
- `consulens_portal_apply_order_policy` (35-79) riscrive totali, tasse e riga coupon di un ordine o abbonamento.
- `consulens_portal_capture_subscription` (81-103) scrive sull'abbonamento i meta `_consulens_subscription_policy`, `_consulens_coupon_code` e `_consulens_subscription_started_at`.
- `consulens_portal_apply_renewal` (105-127) agisce sull'ordine di rinnovo; è idempotente grazie a `_consulens_renewal_applied`. Scrive `_consulens_period_at`, `_consulens_coupon_code` e `_subscription_renewal`.
- `consulens_portal_subscription_date_updated` (141-143): quando cambia `next_payment` ricalcola il prezzo.
- Hook: `woocommerce_order_actions` e `woocommerce_order_action_consulens_refresh_subscription_price` (152-153). Aggiungono l'azione admin "Ricalcola prossimo rinnovo partner".
- WP-CLI: `wp consulens subscriptions-reconcile [--apply]` (156-198). Legge anche il meta legacy `_ccm_coupon_code`.

**`WC/commission-period.php`**
- `consulens_portal_subscription_attributions` (2-22) legge `_consulens_commission_attribution`, versione 1 o 2 con `manualAttribution`.
- `consulens_portal_commission_periods` (25-54) calcola i periodi di competenza.
- Hook:
  - `wcs_renewal_order_created` (priorità 10, righe 57-66): salva `_consulens_period_at` dal `next_payment` **prima** che WooCommerce Subscriptions lo faccia avanzare.
  - `woocommerce_rest_prepare_shop_order_object` (68-74) e `woocommerce_webhook_payload` (76-84): aggiungono `consulens_commission_periods[]` e `consulens_subscription_attributions[]`.

**`WC/settings.php`**
- Opzione `consulens_portal_connector` (autoload no): `{mode:'diagnostic'|'test'|'active', test_codes[≤20], url, secret, events:bool, webhooks:{topic:id}}` (2-5).
- Hook `admin_menu`: pagina WooCommerce > Connessione portale (34-36), con nonce e `manage_woocommerce` (38-96).
- L'URL deve essere HTTPS, senza credenziali, query o porta; il segreto deve avere 32-256 caratteri (18-32).

**`WC/webhooks.php`**
- `consulens_portal_configure_webhooks` (2-23) crea o aggiorna 4 webhook nativi: `order.created`, `order.updated`, `coupon.created`, `coupon.updated`.
  - Destinazione `{url}/api/webhooks/woocommerce`, API `wp_api_v3`.
  - `set_user_id(current admin)`: il payload dipende da quell'utente.
- Filtro `woocommerce_webhook_should_deliver` (priorità 30, righe 34-51): consegna solo coupon e ordini del sistema affiliazioni. Il riconoscimento usa i meta `_consulens_*`, `_ccm_*` e meta legacy come `collaborator_owner` (25-32).

**Chiamate HTTP in uscita dal connector:** nessuna `wp_remote_*`. L'unico canale verso il portale sono i webhook nativi di WooCommerce.

### Plugin B — Consulens Partner Campaigns 0.6.16 (`PC/`)

**`PC/consulens-partner-campaigns.php`**
- Hook:
  - `elementor/widgets/register` (21-24).
  - `register_activation_hook` → `cpc_install` (26).
  - `plugins_loaded`: reinstalla lo schema finché `consulens_partner_schema_version` non vale `'5'` (27-32).
  - `before_woocommerce_init`: incompatibilità `cart_checkout_blocks` (33-38).

**`PC/storage.php`**
- `cpc_install` (3-73) crea 4 tabelle InnoDB:
  - `{prefix}consulens_partner_codes`: id uuid, digest sha256, batch/campaign/partner, tier, revolut_plan, config JSON, scadenza, flag active, revisione, `customer_id`, `trial_order_id`, `annual_order_id`, date prova, `opening_paid`, `annual_paid`. Indici UNIQUE su digest, trial_order_id, annual_order_id e (campaign_id, customer_id).
  - `{prefix}consulens_partner_events`
  - `{prefix}consulens_partner_credit`
  - `{prefix}consulens_partner_scopes`
- `cpc_event` (75-82): chiave `kind:codeId` con `INSERT IGNORE`, quindi un solo evento per tipo e codice.
- `cpc_find` (83-94):
  - Formati accettati: `REV-[BSLPMU]` + 6 caratteri, oppure 10 caratteri, oppure `REV-[BP]-` + 32 hex (riga 85).
  - Limite tentativi: 20 errori per IP ogni 10 minuti, tramite il transient `cpc_guesses_<sha256(REMOTE_ADDR)>`; gli admin sono esclusi (86-92).
- `cpc_snapshot` (99-124) restituisce i dati del cliente al portale: nome, cognome, email, regime, stati e totali ordine, crediti.

**`PC/policy.php`** (funzioni pure)
- `cpc_config` (4-13): convalida la configurazione.
- `cpc_trial_months` (16-21): 6 mesi forfettario, 3 per gli altri regimi.
- `cpc_trial_end` (32-36): calcolo della fine prova.
- `cpc_credit_eligible` / `cpc_credit_cents` (39-47): tetto 5000 centesimi.
- Bundle con ID cablati: `43139` forfettario e `43148` semplificato (50-73).
- `cpc_plan_period` (75-90), `cpc_revolut_plan_tier` (93-96), `cpc_opening_is_free` (100-104).

**`PC/management.php`**
- `cpc_manage` (30-83):
  - Stato per ambito campaign, batch o code, salvato nella tabella scopes.
  - Idempotente per `operationId` (riga 52) e con revisione monotona: una revisione non superiore restituisce 409 (riga 53).
  - Lock advisory `GET_LOCK('consulens_campaign_management')` (25-29) più transazione e `FOR UPDATE`.
- `cpc_purge_unused_campaign` (87-119): cancella solo campagne archiviate e mai usate, e lascia un tombstone `purged`.

**`PC/api.php`** — rotte REST nel namespace `wc/v3`, tutte con `permission_callback` `manage_woocommerce` (2-39):

| Metodo e rotta `wc/v3/consulens-campaigns/…` | Righe | Chiamante nel portale |
|---|---|---|
| `GET capabilities` → `{planCodes, customerLinks, maxBatchSize:500}` | 4 | `lib/revolut-deliveries.ts:31` |
| `POST purge` `{campaignId, confirmCampaignId}` | 5 | `scripts/purge-test-campaigns.ts:11` |
| `POST manage` | 6 | `lib/partner-campaign-management.ts:57` |
| `POST batches` → `cpc_import_batch` | 7, 41-85 | `lib/revolut-deliveries.ts:32` |
| `GET batches/{uuid}` → `{codes:[snapshot]}` | 8-14 | `lib/integrations/partner-campaigns.ts:24` |
| `POST codes/{uuid}/revoke` (409 se il codice è già associato) | 15-19 | `app/api/admin/partner-campaigns/route.ts:117` |
| `POST codes/{uuid}/activate` `{activatedAt}` → `cpc_activate` | 21, 87-98 | `route.ts:113` |
| `GET events` / `POST events/ack` `{eventIds[≤100]}` | 22-38 | **nessuno** |

- Hook cron `cpc_trial_expired` (100-110): imposta `_consulens_trial_status=expired`, emette l'evento `trial.expired` e l'azione `consulens_partner_trial_expired`.

**`PC/checkout.php`** (il nucleo)
- Hook di checkout:
  - `woocommerce_get_shop_coupon_data` (priorità 50, righe 26-37): crea un **coupon virtuale** (`id 0`), quindi i codici non sono post `shop_coupon`.
  - `woocommerce_coupon_get_amount` (100, righe 40-52).
  - `woocommerce_coupon_is_valid` (100, righe 54-63).
  - `woocommerce_check_cart_items` (116-118) e `woocommerce_store_api_cart_errors` (120-122) → `cpc_check_cart` (76-114). I prodotti protetti sono cablati: `43109, 43110, 43111, 43112, 43139, 43148` (riga 67).
  - `woocommerce_checkout_create_order` (priorità 100, righe 124-149): controlla il totale e scrive i meta `_consulens_*`.
  - `woocommerce_checkout_order_created` (priorità 1) → `cpc_claim_order` (151-177). La prenotazione del codice è un `UPDATE … WHERE trial_order_id IS NULL AND revoked=0 AND …` atomico (riga 170).
  - `woocommerce_store_api_checkout_order_processed` (178-181): blocca il checkout Blocks.
- Hook di pagamento e rimborso:
  - `woocommerce_payment_complete`, `woocommerce_order_status_processing`, `woocommerce_order_status_completed` → `cpc_order_paid` (183-214). Emette gli eventi `trial.requested`, `opening.paid`, `annual.paid`, le azioni `consulens_partner_trial_requested` e `consulens_partner_annual_paid`, e avvia la prova.
  - `woocommerce_order_refunded` (216-222): evento `order.refunded.<id>`.
- Shortcode legacy `[consulens_partner_trial]` (224-236) con il relativo handler POST su `template_redirect`: campi `cpc_start`, `cpc_code`, `cpc_regime`, `cpc_opening`, nonce `cpc_trial` (238-255).
- Altri hook:
  - `woocommerce_checkout_registration_required` / `woocommerce_checkout_registration_enabled` (258-263).
  - `woocommerce_before_calculate_totals` (priorità 1000): azzera il prezzo dell'apertura nel bundle (272-285).
  - `woocommerce_admin_order_data_after_billing_address`: mostra `_consulens_revolut_request` (287-290).
- Meta ordine scritti: `_consulens_campaign_code_id`, `_partner_id`, `_campaign_id`, `_campaign_phase` (trial/annual), `_campaign_settings_revision`, `_opening_credit`, `_opening_offer`, `_revolut_request`, `_trial_status`.

**`PC/credit.php`** (registro del credito apertura da €50)
- `cpc_reserve_credit` (29-56): transazione con `SELECT … FOR UPDATE`.
- `cpc_settle_credit` (72-80).
- `woocommerce_get_shop_coupon_data` (priorità 200): coupon sintetico `cpc-credit-<id>` (82-85).
- `woocommerce_checkout_subscription_created` (priorità 100, righe 87-97): salva `_consulens_campaign_credit_code_id` sull'abbonamento.
- `wcs_renewal_order_created` (priorità 200) → `cpc_apply_renewal_credit` (99-145): applica il credito al rinnovo; in caso di incoerenza l'ordine passa a `failed`.

**`PC/trial-subscriptions.php`** (abbonamento di tracciamento a costo zero)
- Prodotti prova cablati `43109-43111` (riga 7).
- Filtri `woocommerce_subscriptions_product_{period, period_interval, length, trial_length, sign_up_fee, price}` (priorità 1000, righe 34-36).
- `woocommerce_checkout_subscription_created` (1000, righe 49-63) e `woocommerce_subscription_status_updated` (1000, righe 64-72).
- `wcs_renewal_order_created` (priorità 1, righe 96-110): annulla o azzera i rinnovi della prova.
- `woocommerce_scheduled_subscription_payment` (priorità −1000, righe 111-119): blocca addebiti automatici.
- `consulens_partner_trial_expired` (120-127): fa scadere l'abbonamento WooCommerce Subscriptions.

**`PC/activation.php`**
- `cpc_start_confirmed_trial` (3-25): imposta data inizio e fine con UPDATE condizionale (riga 11), pianifica `wp_schedule_single_event('cpc_trial_expired')` (riga 21) ed emette `consulens_partner_trial_activated` (riga 23).
- `cpc_repair_pending_trials` su `admin_init` (34-51): riparazione una tantum a gruppi di 20, con cursore in opzione.

**`PC/customer-links.php`**
- `template_redirect` (priorità 1, righe 54-79): legge i parametri GET `revolut_code`, `revolut_checkout`, `revolut_need`, `add-to-cart`. Usa la sessione WooCommerce (`cpc_pending_link`, `cpc_trial_need`), poi `add_to_cart` e `apply_coupon`, e reindirizza per togliere il codice dall'URL.
- `cpc_apply_customer_link` è agganciato a `woocommerce_add_to_cart`, `woocommerce_cart_loaded_from_session` e `woocommerce_before_calculate_totals` (80-82).
- `woocommerce_add_to_cart_validation` (86-89).

**`PC/landing-questionnaire.php`**
- AJAX `wp_ajax_cpc_questionnaire` e **`wp_ajax_nopriv_cpc_questionnaire`** (19-30), solo POST e senza nonce. In risposta: nome prodotto, mesi e URL di checkout con il codice (3-18).
- Shortcode `[consulens_revolut_questionnaire]` con attributo `assistance_url` e testi (31-61). JS e CSS sono inline.

**`PC/elementor-questionnaire.php`**
- Widget `CPC_Elementor_Questionnaire` (3-41): solo controlli di stile e testo; il rendering riusa `cpc_render_questionnaire`.

**`PC/manual-orders.php`**
- `woocommerce_order_applied_coupon` (1, righe 4-38): prenota il codice su un ordine admin; richiede `manage_woocommerce` o `edit_shop_orders`.
- `woocommerce_order_after_calculate_totals` (39-45).
- `woocommerce_order_recalculate_coupons_coupon_object` (47-55).

**`PC/customer-tags.php`**
- Tag AutomateWoo `user_tag` "Revolut" (7-15).
- Tag ActiveCampaign via API v3 con header `Api-Token` (16-54). URL e chiave sono riusati dall'opzione `activecampaign_for_woocommerce_settings`.
- **Questa è l'unica chiamata HTTP in uscita dei plugin:** `wp_safe_remote_request` alla riga 25, diretta ad ActiveCampaign e non al portale.
- Agganciato a `consulens_partner_trial_activated` (66). Il cron `cpc_sync_revolut_customer_tags` ritenta con attesa 60·2^n secondi, al massimo una volta al giorno (85-87).
- Backfill su `admin_init` (89-98).
- Meta ordine: `_consulens_revolut_woo_tag`, `_consulens_revolut_ac_tag`, `_consulens_revolut_tag_attempts`.

**Azioni senza consumatore.** `consulens_partner_trial_requested` e `consulens_partner_annual_paid` non hanno ascoltatori. Il commento in `PC/checkout.php:203` cita un'integrazione di attivazione del servizio che non esiste.

---

## 2. Protocollo tra portale e WordPress

### 2a. Il portale chiama WordPress
- Autenticazione per tutte le chiamate: `Authorization: Basic base64(WOOCOMMERCE_CONSUMER_KEY:WOOCOMMERCE_CONSUMER_SECRET)` verso `${WOOCOMMERCE_URL}/wp-json/wc/v3/...` (`lib/integrations/woocommerce.ts:167-206`, `lib/integrations/partner-campaigns.ts:8-21`). La chiave deve appartenere a un utente con `manage_woocommerce` ed essere read/write (`PC/README.md:100`).
- Il client accoda le richieste e ritenta solo le letture; partner-campaigns usa un timeout di 20 s.

**API REST native di WooCommerce:**
- `GET coupons`, `orders`, `products`, `products/{id}/variations`, `customers/{id}`, con paginazione tramite gli header `x-wp-total` / `x-wp-totalpages`.
- `POST /PUT /DELETE ?force=true coupons/{id}`. "Disattivare" significa mettere `date_expires` a ieri. Il portale scrive questi meta (`app/api/admin/coupons/route.ts:204-230`):
  - `_consulens_coupon_policy` (schema v1)
  - `_consulens_managed_by=portal`, `_consulens_coupon_id`, `_consulens_schema_version=1`
  - circa 15 meta legacy `_ccm_*`, tra cui `_ccm_is_active`
- `GET /PUT subscriptions/{id}` (API di WooCommerce Subscriptions). Il PUT scrive il meta `_consulens_commission_attribution = {firstOrderId, couponCode, version:1|2, manualAttribution?}` (`woocommerce.ts:296-300`).

**Endpoint custom delle campagne** (tabella del §1, `PC/api.php`):
- `POST batches`. Payload:
  ```
  {batchId, campaignId, partnerId (uuid),
   config:{trialProducts:{forfettario,semplificato,ordinario}, openingProductId, annualProductIds[]},
   tier:'base'|'premium', revolutPlan:'standard'|'plus'|'premium'|'metal'|'ultra'|null,
   expiresAt, campaignActive, batchActive,
   codes:[{id, digest:sha256(UPPER(trim(code))), tier, expiresAt, active}]}   // ≤500 codici
  ```
  - Idempotenza: i codici già presenti con identità uguale vengono saltati, non riscritti; un'identità diversa restituisce 400; il tombstone impedisce di ricreare campagne cancellate.
  - Lock advisory più transazione. Risposta `{ok, quantity, planAware:true}`.
- `POST manage`. Payload: `{operationId, scope, id, campaignId, values:{revision, name|note, config, tier, expiresAt, expiresOverride, isActive, deletedAt}}`. Idempotente per `operationId`; ordinamento garantito da `revision`; errori 409 o 503.
- `POST codes/{id}/activate`. Payload `{activatedAt:"YYYY-MM-DDTHH:MM:SSZ"}`; idempotente, perché una prova già avviata restituisce le date esistenti.
- `consulens-portal/v1/status` e `/preview` sono solo diagnostici (vedi il punto sull'autenticazione al §1).

### 2b. WordPress invia webhook al portale
- Sono webhook nativi WooCommerce, consegnati in modo asincrono tramite Action Scheduler.
  - Topic: `order.created`, `order.updated`, `coupon.created`, `coupon.updated`.
  - Destinazione: `POST {url}/api/webhooks/woocommerce`.
  - Segreto: lo stesso valore di `WOOCOMMERCE_WEBHOOK_SECRET`.
- Firma: `X-WC-Webhook-Signature = base64(HMAC-SHA256(corpo grezzo, segreto))`. Il portale la verifica con confronto a tempo costante (`app/api/webhooks/woocommerce/route.ts:13-18,37-39`). Altri header usati: `X-WC-Webhook-Topic` e `X-WC-Webhook-Delivery-ID`.
- Ping di attivazione: arriva senza firma, con corpo `webhook_id=N`. Il portale lo accetta tramite `lib/integrations/woo-webhook-protocol.ts`.
- Payload: JSON standard REST v3 di ordine o coupon, più due campi:
  - `consulens_commission_periods[] = {productId, variationId, months:1|3|12, startedAt, periodAt}`
  - `consulens_subscription_attributions[] = {subscriptionId, firstOrderId, couponCode, manualAttribution?}`
- Filtro: vengono consegnati solo ordini e coupon del sistema affiliazioni (`WC/webhooks.php:34-51`). **Gli ordini con codici Revolut non arrivano mai al portale via webhook**: il coupon virtuale ha `id 0`, quindi `consulens_portal_affiliate_coupon` restituisce false. Il portale li vede solo leggendo `GET batches/{id}` ("Aggiorna utilizzi").
- Idempotenza lato portale: deduplica su (platform, `x-wc-webhook-delivery-id`) e permette di ritentare eventi in errore o bloccati da più di 10 minuti (`lib/integrations/webhook-store.ts:15-43`). Tre limiti:
  - Se manca l'header, il portale genera un UUID casuale e la deduplica salta (`route.ts:47`).
  - WooCommerce genera un nuovo delivery ID a ogni consegna, quindi l'idempotenza di business dipende da `processWooOrder`.
  - Il portale risponde 500 quando l'elaborazione fallisce. WooCommerce non ritenta e, per impostazione standard, sospende il webhook dopo errori ripetuti: il README lo segnala (`WC/README.md:55-56`).
- Coda eventi partner (pull): `GET events` / `POST events/ack`. Gli eventi sono `trial.requested`, `trial.activated`, `trial.expired`, `opening.paid`, `annual.paid`, `order.refunded.<orderId>`, con chiave `kind:codeId`. **Il portale non la usa.**

---

## 3. Classificazione

| Funzionalità | File:righe | Classe | Motivo |
|---|---|---|---|
| Validazione coupon portale al checkout | `WC/checkout.php:36-76` | Deve restare | filtro `woocommerce_coupon_is_valid` |
| Sconto per prodotto/variante | `WC/checkout.php:78-103` | Deve restare | filtro `woocommerce_coupon_get_discount_amount` |
| Valutatore della policy (fase dall'anniversario) | `WC/policy.php:26-95` | Deve restare (copiabile anche in .NET per le anteprime) | il checkout non deve chiamare il portale (`docs/woocommerce-connector.md:18-20`) |
| Cattura policy e prezzo ricorrente sul nuovo abbonamento | `WC/subscriptions.php:81-103` | Deve restare | `woocommerce_checkout_subscription_created` |
| Ricalcolo del rinnovo prima dell'addebito | `WC/subscriptions.php:105-127` | Deve restare | `wcs_renewal_order_created`, ordine non ancora pagato |
| Riallineamento al cambio di `next_payment` | `WC/subscriptions.php:130-143` | Deve restare | `woocommerce_subscription_date_updated` |
| Azione admin "Ricalcola rinnovo" | `WC/subscriptions.php:146-153` | Deve restare (o eliminabile) | schermata ordine WooCommerce |
| WP-CLI `subscriptions-reconcile` | `WC/subscriptions.php:156-198` | Eliminabile dopo la riconciliazione | operazione una tantum |
| Cattura `_consulens_period_at` | `WC/commission-period.php:57-66` | Deve restare | il dato si perde dopo che WooCommerce Subscriptions avanza la data |
| Aggiunta di periodi e attribuzioni a REST e webhook | `WC/commission-period.php:2-54,68-84` | Spostabile, ma sconsigliato | il portale potrebbe calcolarli con N chiamate all'API Subscriptions; il filtro è in sola lettura e non espone nulla |
| Creazione automatica dei 4 webhook | `WC/webhooks.php:2-23` | Spostabile | il portale .NET può creare i webhook con `POST/PUT /wc/v3/webhooks` |
| Filtro di consegna (solo ordini affiliati) | `WC/webhooks.php:25-51` | Deve restare se si vuole limitare i dati inviati | altrimenti il portale riceve i dati personali di tutti gli ordini |
| Pagina admin "Connessione portale" | `WC/settings.php:34-96` | Semplificabile | serve solo `mode`/`test_codes` leggibili da WP (opzione o costante); URL e segreto spariscono se i webhook li crea il portale |
| REST `status` / `preview` | `WC/consulens-portal-connector.php:28-85` | Eliminabile | diagnostica; `preview` è una funzione pura riscrivibile in .NET |
| Tabelle codici e crediti, prenotazione atomica del codice | `PC/storage.php:3-73`, `PC/checkout.php:151-176` | Deve restare (copia locale) | lettura sincrona al checkout più UPDATE condizionale e UNIQUE nello stesso database MySQL dell'ordine |
| Tabella scopes, revisioni, override, lock | `PC/management.php:2-83` | Spostabile | il portale può calcolare lo stato effettivo per codice e inviarlo già pronto a un unico endpoint di upsert |
| Coda eventi e `events`/`ack` | `PC/storage.php:75-82`, `PC/api.php:22-38` | Eliminabile | nessun consumatore |
| `capabilities` | `PC/api.php:4` | Eliminabile | serviva solo a verificare la versione |
| `purge` | `PC/management.php:87-119` | Eliminabile dopo la pulizia dei dati di test | operazione una tantum |
| `activate` manuale | `PC/api.php:87-98` | Eliminabile a termine | dalla 0.5.2 la prova parte da sola; oggi la usa il pulsante "Avvia prova" del portale |
| Import lotti, snapshot, revoca | `PC/api.php:7-19,41-85` | Deve restare (come endpoint) | è il canale di scrittura e lettura della copia locale; la convalida della config può spostarsi nel portale |
| Coupon virtuale, importo, validità | `PC/checkout.php:26-63` | Deve restare | hook coupon di WooCommerce |
| Controlli carrello e blocco Store API | `PC/checkout.php:76-122,178-181` | Deve restare | hook carrello e checkout |
| Meta ordine e controllo dei totali | `PC/checkout.php:124-149` | Deve restare | `woocommerce_checkout_create_order` |
| Registrazione account obbligatoria | `PC/checkout.php:258-263` | Deve restare | filtri del checkout |
| Pagamento e rimborso → stato codice e avvio prova | `PC/checkout.php:183-222`, `PC/activation.php:3-32` | Deve restare | hook di pagamento e rimborso |
| Scadenza prova via WP-Cron | `PC/activation.php:21`, `PC/api.php:100-110` | Deve restare finché esiste l'abbonamento di tracciamento | agisce sullo stato in WooCommerce Subscriptions |
| Abbonamento di tracciamento a zero | `PC/trial-subscriptions.php` (tutto) | Deve restare, oppure eliminabile con una decisione di prodotto | se 43109-43111 diventano prodotti semplici virtuali (già ammessi, riga 18) il file non serve più |
| Credito €50 e rinnovi | `PC/credit.php` (tutto) | Deve restare finché esistono crediti storici, poi eliminabile | l'offerta del 16/11/2026 non crea nuovi crediti (`docs/campagne-partner.md:3`) |
| Bundle 43139/43148 e prezzo apertura | `PC/checkout.php:266-285`, `PC/policy.php:50-73` | Eliminabile a termine | bundle non più necessari; prima verificare ordini e carrelli storici |
| Link `?revolut_code=` | `PC/customer-links.php` | Deve restare | sessione e carrello WooCommerce |
| Logica del questionario e AJAX pubblico | `PC/landing-questionnaire.php:3-30` | Spostabile, con un compromesso | il portale ha digest e snapshot e può costruire l'URL di checkout; lo stato "usato" è aggiornato solo all'ultimo refresh, ma il checkout ricontrolla comunque |
| Rendering questionario (shortcode, widget Elementor) | `PC/landing-questionnaire.php:31-61`, `PC/elementor-questionnaire.php` | Deve restare se la landing resta in Elementor | in alternativa un widget HTML che incorpora uno script del portale (serve CORS) |
| Shortcode legacy `[consulens_partner_trial]` e handler POST | `PC/checkout.php:224-255` | Eliminabile | sostituito dal questionario dalla 0.6.1 |
| Ordini manuali admin | `PC/manual-orders.php` | Deve restare | hook di modifica ordine nell'admin |
| Tag AutomateWoo `user_tag` | `PC/customer-tags.php:7-15` | Deve restare (o eliminabile se non serve) | tassonomia WP senza API REST |
| Tag ActiveCampaign e relativi retry | `PC/customer-tags.php:16-87` | Spostabile | il portale ha già `ACTIVECAMPAIGN_API_URL/KEY` (`docs/activecampaign.md:3-6`) |
| Backfill e riparazioni su `admin_init` | `PC/activation.php:34-51`, `PC/customer-tags.php:89-98` | Eliminabile | si chiudono da sole impostando un'opzione a `'1'` |
| Visualizzazione della richiesta nell'ordine admin | `PC/checkout.php:287-290` | Deve restare | UI admin WooCommerce, banale |

---

## 4. Footprint PHP minimo e superficie di attacco

**Cosa resterebbe: un unico plugin "adapter" più piccolo.**
- Valutatore policy più i 5 hook coupon/abbonamenti/rinnovi del connector.
- Cattura di `_consulens_period_at`, filtro di consegna webhook e filtro di arricchimento (facoltativo).
- Modalità del motore come opzione o costante.
- Nel plugin campagne:
  - Tabelle: codici e crediti (crediti solo finché ce ne sono di storici).
  - Rotte `wc/v3`: `batches` (upsert con stato effettivo), `batches/{id}` (snapshot) e `revoke`.
  - Hook: checkout, prenotazione, pagamento e rimborso, link cliente, ordini manuali.
  - Cron di scadenza e `trial-subscriptions` finché le prove restano abbonamenti.
  - Tag AutomateWoo se serve.

**Superficie pubblica che resta:**
1. **Inserimento coupon in carrello e checkout**, per qualsiasi visitatore: passa da `cpc_find` (`PC/checkout.php:26`, `PC/storage.php:83-94`).
2. **GET `?revolut_code=` sulle pagine prodotto e checkout** (`PC/customer-links.php:54-79`): crea una sessione ospite e modifica il carrello.
3. **AJAX nopriv `cpc_questionnaire`**, se il questionario non si sposta: rivela se un codice è valido (prodotto e URL) senza nonce, con lo stesso messaggio per codici inesistenti, usati o scaduti.
4. **Endpoint da togliere:** `cpc_start` in POST su ogni `template_redirect` (con nonce, ma il nonce degli ospiti è uguale per tutti e può finire in cache), e le rotte `consulens-portal/v1`.

**Superficie autenticata:**
- `wc/v3/consulens-campaigns/*`: Basic auth con chiavi WooCommerce su HTTPS e permesso `manage_woocommerce`. `GET batches/{id}` espone nome ed email dei clienti.
- WP-CLI: solo con accesso al server.

**Nessun upload di file e nessuna API REST pubblica:** tutte le rotte REST richiedono `manage_woocommerce`.

**Rischi da segnalare:**
- **Codici indovinabili.** I nuovi codici `REV-X` + 6 caratteri su un alfabeto di 32 hanno 32^6 ≈ 1,07×10⁹ combinazioni (circa 30 bit) per prefisso. I vecchi da 10 caratteri ne hanno circa 2^50. Il limite di 20 errori per IP ogni 10 minuti si aggira cambiando IP e, se dietro un proxy `REMOTE_ADDR` è condiviso, può bloccare utenti legittimi (da verificare su SiteGround). Con N codici attivi per prefisso servono in media circa 2^30/N tentativi: con 6.000 codici sono circa 179.000. L'impatto è il furto di prove gratuite e il blocco del cliente legittimo. Nel nuovo design servono codici più lunghi o un rate limit sull'edge (WAF).
- **`admin_init` scatta anche sulle chiamate admin-ajax anonime.** Il traffico pubblico del questionario può quindi avviare i batch di riparazione e backfill (`PC/activation.php:51`, `PC/customer-tags.php:89`) finché non si chiudono.
- **ID prodotto cablati** nel codice: `PC/checkout.php:67`, `PC/trial-subscriptions.php:7,26`, `PC/policy.php:50`.
- **Webhook legato a un admin.** Il webhook appartiene all'admin che lo ha configurato (`WC/webhooks.php:18`): se quell'utente viene rimosso, la consegna si rompe.

---

## 5. Deploy

**Hosting e domini**
- Hosting SiteGround. Il portale è un progetto Node.js su `collaborazioni.consulens.online` (Node 22, preset Next.js, comando `npm run build`) (`docs/pubblicazione.md:16-22`).
- Negozio e portale stanno sullo **stesso account**: quota disco e inode sono condivise (`docs/deploy-minimo.md:29-40`).
- Negozio WordPress: `https://consulens.online`, con landing `/revolut` e `/checkout/` (`PC/README.md:25,273,281`).
- Altri domini: ActiveCampaign `https://consulensonline.api-us1.com`; SMTP Google con password per app, mittente `noreply@consulens.online`.

**Database e archiviazione**
- Portale: PostgreSQL (`DATABASE_URL`, `DATABASE_SSL`). WordPress: MySQL, da non modificare per i rilasci del portale (`docs/pubblicazione.md:69-70`).
- Allegati del portale: dalla migrazione 0018 stanno nella tabella `private_files` di PostgreSQL, in base64. `CONTRACT_STORAGE_DIR` e `MATERIAL_STORAGE_DIR` servono solo a leggere i vecchi file. La cartella `storage/` locale è esclusa dai pacchetti (`docs/pubblicazione.md:50-58`). I plugin PHP non salvano file.

**Variabili d'ambiente del portale**
- Base: `APP_URL`, `DATABASE_URL`, `DATABASE_SSL`, `AUTH_SECRET`.
- Email: `SMTP_HOST`, `SMTP_PORT` (465 o 587), `SMTP_USER`, `SMTP_FROM`, `SMTP_PASSWORD`.
- WooCommerce: `WOOCOMMERCE_URL`, `WOOCOMMERCE_CONSUMER_KEY`, `WOOCOMMERCE_CONSUMER_SECRET`, `WOOCOMMERCE_WEBHOOK_SECRET`.
- Stripe: `STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET` (`lib/integrations/config.ts`).
- Pagamenti mensili: `MONTHLY_PAID_COLLABORATOR_ID`, `CRON_SECRET`.
- ActiveCampaign: `ACTIVECAMPAIGN_API_URL`, `ACTIVECAMPAIGN_API_KEY`.
- Da rimuovere: `DATABASE_DIAGNOSTICS_ENABLED`, `DATABASE_DIAGNOSTICS_TOKEN`.

**Configurazione lato WordPress**
- Costanti: `CONSULENS_PORTAL_CHECKOUT_ENABLED` (solo non-production), tipo di ambiente WP, eventualmente `DISABLE_WP_CRON` e `ACTIVECAMPAIGN_FOR_WOOCOMMERCE_DB_SETTINGS_NAME`.
- Opzioni: `consulens_portal_connector`, `consulens_partner_schema_version`, `consulens_partner_auto_activation_*`, `consulens_revolut_tags_*`.

**Cron**
- Portale: uno scheduler esterno deve fare ogni giorno `POST https://collaborazioni.consulens.online/api/jobs/monthly-payments` con `Authorization: Bearer <CRON_SECRET>`, orario consigliato 12:00 UTC, soglie calcolate in Europe/Rome. In alternativa: `node --import tsx scripts/monthly-payments.ts --apply` (`docs/pagamenti-mensili.md:13-28`).
- WordPress:
  - eventi singoli WP-Cron `cpc_trial_expired` e `cpc_sync_revolut_customer_tags`;
  - Action Scheduler per la consegna dei webhook;
  - pagamenti pianificati di WooCommerce Subscriptions.
  - Se è attivo `DISABLE_WP_CRON` serve un cron di sistema (`PC/README.md:253`).

**Pacchetti**
- `scripts/package-production.mjs` produce due file:
  - `outputs/consulens-portale-produzione.zip`: nel ZIP `build` diventa `db:migrate && next build`, con dipendenze dirette bloccate.
  - `outputs/consulens-portal-connector-0.4.6.zip`: cartella radice `woocommerce-connector/`, file PHP compresi.
- `scripts/package-partner-campaigns.mjs` produce `outputs/consulens-partner-campaigns-0.6.16.zip`: cartella radice `consulens-partner-campaigns/`, ammessi solo `.php` e `.md`.

**Installazione e rilascio**
- I plugin si installano da WP admin → Plugin → Aggiungi → Carica plugin, sostituendo la versione esistente.
- Ordine: **prima il plugin, poi il portale**.
- L'attivazione di Partner Campaigns crea le tabelle; quelle del portale le crea la migrazione Drizzle inclusa nel build.
- Connector: partire in modalità Diagnostica con l'invio eventi spento, poi Test con una lista di codici ammessi, poi Operativa (`WC/README.md:7-24`).
- `docs/pubblicazione.md:11` cita ancora il connector 0.4.0, mentre lo script produce la 0.4.6: la documentazione non è aggiornata.

**Fuori dall'ambito WordPress (solo portale)**
- YouTrust non è implementato e l'accesso API è sospeso; è previsto un webhook HMAC `x-yousign-signature-256` (`docs/firma-youtrust.md:7,39`).
- Le segnalazioni verso ActiveCampaign usano il tag `leadCollaborazioni`, con timeout di 20 s e nessun retry (`docs/activecampaign.md`).

**Test.** Il comportamento di riferimento per la riscrittura è coperto da test PHP con stub in `tests/*.php`, lanciati con `npm run test:php`: per esempio `woo-connector.php`, `partner-campaigns.php`, `partner-trial-subscriptions.php`, `partner-questionnaire.php`.
