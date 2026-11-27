# Inventario del portale attuale (Next.js)

> Specifica di partenza per la migrazione: cosa fa oggi il portale `portale-affiliazioni-consulens`, con file e righe del codice di origine (stato del 27/11/2026). Il piano è in [piano-migrazione.md](piano-migrazione.md); i plugin PHP sono in [inventario-plugin-php.md](inventario-plugin-php.md).

Fonti: `app/page.tsx` per intero, tutte le route `app/api/**`, `lib/`, `lib/integrations/`, `components/*.tsx`, `proxy.ts`, `next.config.ts`, `app/chatgpt-auth.ts` e `scripts/`. I plugin PHP sono descritti a parte.

Tutti i percorsi sono relativi alla radice del vecchio repository `portale-affiliazioni-consulens`.

**Architettura in breve.** Tutta la UI è una SPA client in `app/page.tsx`. Il componente `Home` (L2713-2767):
- chiama `GET /api/auth/me`;
- poi sceglie fra `LoginScreen`, `AdminPortal` e `PartnerPortal`;
- se l'utente è super_admin e l'URL contiene `?viewAs=<collaboratorId>`, apre `PartnerPortal` in anteprima.

Le altre pagine:
- `/campagne-partner` fa solo redirect a `/?section=campaigns`;
- `/password-dimenticata` e `/reimposta-password` usano `components/password-recovery-form.tsx`.

---

## 1. Portale PARTNER: schermate e azioni

Le tab sono definite in `PartnerPortal` (page.tsx L2654-2711), ognuna con il permesso che la abilita:

| Tab | Permesso |
|---|---|
| Cruscotto | `dashboard` |
| Presenta lead | `leads` |
| Rete | `network` |
| Listino servizi | `services` |
| Materiali | `materials` |
| Contratto | `contracts` |

Regole di visibilità e caricamento:
- Le tab mostrate dipendono da `collaborator.portalPermissions`. Se l'array è vuoto (è il default del DB), si vedono **tutte**, Rete compresa (L2669-2671).
- I dati arrivano da un unico `GET /api/portal/data`. In anteprima admin la chiamata diventa `?collaboratorId=`.

**Header**
- Nome, avatar e tipo del collaboratore.
- Dialog "Profilo e sicurezza" (`PartnerProfileDialog`, L2483-2551): cambio email e/o password, sempre con la password attuale. Chiama `POST /api/auth/profile`.
- Logout.
- In anteprima admin: banner "Sessione come collaboratore", nessun profilo e nessun logout.

**Cruscotto** (`DashboardView`, L503-565)
- Saluto con il nome.
- "Codice partner": il primo coupon attivo, con pulsante copia.
- Chip di tutti i coupon attivi, copiabili.
- Tracking link `consulens.online/go/{trackingSlug}/`.
- Pulsante "Aggiorna dati".
- Se `commissions` è abilitato (o i permessi sono vuoti):
  - KPI: Totale competenza (commissioni dirette non annullate), Liquidato (`paid`), Da pagare (`payable`);
  - link "Vedi le regole del contratto";
  - tabella "Retrocessioni": data, codice coupon, ordine, cliente, tipo (fase), importo, stato e data di liquidazione.
- Separazione diretta/rete (L507-512): una commissione è "diretta" se `ruleSnapshot.commissionType==="direct"`. Se il tipo manca, è diretta quando la vendita non appartiene a un collaboratore della rete.
- La fase si calcola con `commissionPhase` (L492-497): Rettifica, Manuale, Rinnovo o Prima vendita.

**Presenta lead** (`LeadView`, L619-684)
- Campi del form: nome, cognome, email, telefono, azienda, P.IVA, servizio, note, consenso obbligatorio.
- "Servizio" è una select costruita dalle righe prodotto della regola payout del contratto attivo, più la voce "Altro / da definire". Se non ci sono righe diventa un campo libero.
- Invio con `POST /api/leads`.
- Riepilogo: totali, in lavorazione (submitted/contacted/qualified), acquisite (won).
- Storico con filtro per stato.

**Rete** (`NetworkView`, L567-617)
- KPI: collaboratori nella rete (di cui attivi), conversioni approvate, guadagno dalla rete (di cui liquidato).
- Tabella per collaboratore: ruolo, codici affiliato, stato, conversioni, valore generato (somma del `netTotal` delle vendite che hanno commissioni di rete), guadagno di rete.
- Tabella "Movimenti della rete".
- La rete comprende i discendenti nella gerarchia e i `sourceCollaboratorId` delle commissioni di rete ricevute (`portal/data` L42-55).

**Listino servizi** (`ServicesView`, L686-759)
- Catalogo WooCommerce da `GET /api/portal/woocommerce-products`.
- Selettore coupon: solo coupon attivi che non iniziano con `SEGNALAZION`.
- Calcolo del prezzo scontato (L709-728):
  - modalità `product`: sconto per variante, altrimenti per prodotto;
  - modalità globale: liste include/exclude;
  - sconto percentuale o fisso.
- Ricerca per nome, variante o SKU.
- Le varianti con fatturazione automatica mostrano un prezzo per ciascuna variante.
- Link "Apri prodotto".

**Materiali** (`MaterialsView`, L761-777)
- Ricerca, filtro per categoria, elenco.
- Azione "Scarica" (`/api/materials/{id}/download`) oppure "Apri link" per i link esterni.

**Contratto** (`ContractView`, L779-813)
- Mostra il contratto con stato effettivo `signed_active`, altrimenti il primo disponibile.
- Stato effettivo: un contratto firmato con scadenza passata appare "Scaduto" (L241-245).
- Download della copia firmata.
- Dati: numero, partner, prima firma, decorrenza, scadenza, rinnovo (tacito ogni N mesi, oppure ricorrente o non previsto), termini.
- Storico rinnovi.
- Condizioni economiche (`PartnerPayoutDetails`, L377-413): righe per prodotto e variante, con Prima vendita, Rinnovo e Dalla rete. Gli importi fissi con fatturazione automatica sono scalati per `months/12`.

**Login** (`LoginScreen`, L424-482): email, password, "Ricordami su questo dispositivo", link "Password dimenticata?".

**Recupero password** (`components/password-recovery-form.tsx`)
- Il token si legge dal fragment `#token=` e viene subito rimosso dall'URL.
- Form email, oppure nuova password e conferma.

---

## 2. Back office ADMIN: sezioni, campi, filtri, azioni, dialog

**Navigazione** (`AdminPortal`, L2553-2652), ogni voce filtrata dal permesso:
Panoramica, Collaboratori (`collaborators`), Segnalazioni (`leads`), Coupon, Campagna Revolut, Crediti Revolut (tutte e tre `coupons`), Commissioni (`commissions`), Materiali (`materials`), Contratti (`contracts`), Integrazioni (`integrations`), Utenti admin (`admin_users`, solo super_admin).
- La sezione "Vendite" (`view==="sales"`) è implementata in `AdminSection` (L1451) ma **non è nel menu**, quindi è irraggiungibile.

**Elementi comuni**
- Pulsante "Nuovo" in tutte le sezioni tranne overview, leads, sales, integrations e campaigns.
- Dialog "Cambia password" (`POST /api/auth/password`), toast, logout.
- I pulsanti Bell (notifiche) e "Filtri" sono decorativi.
- Il caricamento iniziale chiama `/api/portal/data` e `/api/admin/integrations` (GET di sola configurazione).
- Il parametro URL `?section=campaigns|credits` è rispettato.

**Panoramica** (`AdminDashboard`, L838-937)
- Card WooCommerce e Stripe collegati, numero di link coupon in errore.
- Metriche: collaboratori attivi per tipo, valore generato, commissioni maturate, coupon attivi.
- Insight: chi vende di più, miglior rendimento (vendite ÷ commissioni), spesa per partnership.
- Grafici: top 7 per vendite, top 7 per costo (pagato / da pagare / in attesa), mix di vendite per tipo.
- Commissioni recenti (5) e box "Da gestire": pending, contratti in revisione, errori di sincronizzazione.
- "Sincronizza ora" (`scope all`).
- Tutto è calcolato lato client.

**Collaboratori**
- Tabella: nome/email, ruolo, partner padre, numero coupon, vendite, commissioni, stato.
- Ricerca testuale.
- Pulsante "Sincronizza collaboratori".
- `CollaboratorEditor` (L1717-1854) ha tre blocchi:
  - **Anagrafica:** nome, email, ruolo (partner/affiliate/influencer), padre (esclusi sé stesso e i discendenti), tracking slug, stato attivo/sospeso, subordinati in sola lettura.
  - **Visibilità portale:** checkbox dashboard, leads, commissions, services, materials, contracts, network. Il default per i nuovi è tutto tranne `network`. Coupon e contratti associati in sola lettura.
  - **Accesso partner:** nessuno, attivo o sospeso, con password temporanea e conferma.
- Azioni:
  - Salva: `POST /api/admin/collaborators`, poi `POST /api/admin/partner-users`;
  - Sospendi e Elimina: `DELETE` con `action=delete`;
  - "Anteprima portale" apre `/?viewAs=id` in una nuova tab.

**Segnalazioni**
- Tabella: data, contatto, azienda, servizio, segnalato da, stato.
- `LeadEditor` (L1521-1546):
  - dettaglio con codice coupon;
  - stato ActiveCampaign (`LeadActiveCampaignStatus`, chiama `GET /api/admin/leads?id=`);
  - select stato (submitted, contacted, qualified, won, lost);
  - note interne.

**Coupon**
- Tabella: codice, principale, associati, beneficiari, sconto, piattaforme, utilizzi (vendite), stato sync.
- Link "Campagne partner · Revolut" e pulsante "Sincronizza coupon".
- `CouponEditor` (L1856-2147):
  - codice (maiuscolo, immutabile dopo la creazione; `SEGNALAZION*` forza il tipo lead), collaboratore principale, tipologia (diretto/segnalazione), valuta EUR, massimo utilizzi;
  - piattaforme WooCommerce e Stripe. Quelle già collegate sono bloccate e sempre reinviate (L1947), quindi dalla UI non si può scollegare una piattaforma;
  - collaboratori associati, con ricerca e "seleziona visibili";
  - riconoscimento retrocessioni: "Tutti gli associati" oppure "Solo scelti", con lista beneficiari;
  - sconto:
    - unico: percentuale o fisso, con valore;
    - per prodotto: aggiunta per servizio, % "Prima annualità · ogni rata" e % "Dal 13° mese";
  - durata: `first_payment` ("solo primo anno, tutte le rate") oppure `all_renewals`, con sconto dal 13° mese;
  - scadenza facoltativa e ID prodotti Stripe.
- Azioni: Disattiva, Elimina, "Riattiva e salva".

**Campagna Revolut** e **Crediti Revolut** (`components/partner-campaign-manager.tsx`)
- Selettore campagna e "Mostra elementi eliminati".
- "Nuova campagna": dialog con partner (preselezionato quello col nome Revolut), nome, ID dei prodotti prova forfettario/semplificato/ordinario (default 43109/43110/43111), apertura 43112 (campo nascosto), piani annuali "6641, 34129, 35143".
- "Nuovo lotto": piano Revolut, quantità, scadenza. Oltre 500 codici diventa automaticamente una consegna.
- Box export con il CSV dei codici appena generati.
- `RevolutCodeDeliveries`: consegne cumulative per i 5 piani, con progress bar, Riprendi/Interrompi ed "Esporta codici (EN)".
- Tabella lotti: nome, piano, quantità, scadenza, sincronizzazione, con azioni Sincronizza, Aggiorna utilizzi, "Recupera codici da CSV", Modifica, Disattiva/Riattiva/Ripristina, Elimina.
- Tabella "Prove e acquisti": cliente/codice (copia), ordine prova, fine prova, apertura, ordine piano, credito usato/residuo, stato (`codeStatus` L22-32), con azioni "Avvia prova" e controlli.
- Filtri: lotto, piano, utilizzo. "Esporta acquisti (EN)".
- Banner delle operazioni pendenti con "Riprova sincronizzazione".
- Dialog: modifica campagna/lotto/codice, eliminazione.
- **Crediti** (`components/partner-credit-report.tsx`):
  - metriche: clienti, credito residuo, utilizzato, prenotato;
  - ricerca, filtro stato (remaining/available/reserved/exhausted/all), paginazione da 25;
  - "Aggiorna crediti" fa un loop lotto per lotto.

**Commissioni**
- Strumenti in alto:
  - "Collega abbonamento" (`components/subscription-attribution-dialog.tsx`): ID abbonamento, ID primo ordine, modalità manuale (principale, tipologia lead/diretto, beneficiari di rete) oppure "dal coupon"; prima verifica poi conferma con revisione;
  - "Ricalcolo storico" per coupon.
- Filtri: ricerca, stato, beneficiario, tipo (Prima vendita, Rinnovo, Rete, Rettifica, Manuale).
- Selezione multipla di pending/payable:
  - "Approva (n)";
  - "Registra pagamento (n)" apre `CommissionPaymentDialog` (data, riferimento ≤180, note ≤1000).
- Colonna "Tipologia": Storico WooCommerce (reason che inizia con "Importata dal registro commissioni CCM"), Manuale/rettificata, Retrocessione rete, Automatica.
- `CommissionEditor` (L2149-2245): beneficiario, vendita, importo (negativo ammesso per storno), valuta, stato, regola payout, motivazione; se `paid` anche data, riferimento e note. Azioni Elimina (non per `paid`) e Approva (se pending).
- "Sincronizza commissioni" (`scope sales`).

**Materiali**
- Tabella: titolo, categoria, formato, versione, dimensione, visibilità, stato.
- `MaterialEditor` (L1638-1715): titolo, categoria (datalist), versione, visibilità (all/partner/affiliate/influencer/selected), descrizione, destinatari se "selected", file o link HTTPS, visibile sì/no. Azione Elimina.

**Contratti**
- Filtri per stato e per collaboratore; pulsante "Regole payout".
- `PayoutRulesManager` + `PayoutRuleForm` (L1090-1206):
  - nome, valuta, tipo (product/percentage/fixed), valore;
  - righe prodotto aggiunte per "voce del contratto" (servizio);
  - switch "Applica ai rinnovi", "Predefinita", "Attiva", con valore rinnovo;
  - conteggi d'uso e Disattiva.
- `ProductPayoutRows` (L1048-1088): per riga prodotto/variante, tipo valore (€ o %), lead/diretto per prima vendita, rinnovo, rete e rinnovo rete, più anteprima degli importi per variante di fatturazione (`× months/12`).
- `ContractEditor` (L2247-2422):
  - numero (default `PART-YYYY-`), collaboratore, stato (to_review, sent_for_signature, signed_active, expired), tipologia (Partnership, Affiliazione, Influencer / campagna), decorrenza, scadenza;
  - ricorrente; rinnovo tacito (durata 1/3/6/12/24/36 mesi), modalità approvazione/automatico, preavviso (default 60);
  - payout: regola esistente oppure nuova (nome, calcolo, valore, rinnovi, "Salva come predefinita", righe prodotto). La nuova regola viene creata con `POST /api/admin/payout-rules` prima del contratto;
  - termini;
  - PDF firmato: carica, sostituisci, rimuovi, scarica;
  - "Analizza contratto" (OpenAI) precompila una nuova regola per prodotto con livello di attendibilità ed evidenza;
  - storico rinnovi ed Elimina.

**Integrazioni** (L1413-1424)
- Card WooCommerce e Stripe: coupon collegati, ordini/pagamenti acquisiti, errori.
- "Verifica connessione" (`IntegrationDetails`, L946-991): `GET /api/admin/integrations?test=1`, URL webhook copiabile, segreto configurato sì/no, ultimi 5 eventi webhook.
- "Riconcilia tutto".

**Utenti admin** (solo super_admin)
- Tabella: nome/email, ruolo, permessi, ultimo accesso, stato.
- `AdminUserEditor` (L1548-1636):
  - nome, email, ruolo (super_admin, admin, accounting, support), stato (non ci si può sospendere da soli), password;
  - checkbox permessi: collaborators, leads, coupons, commissions, materials, contracts, integrations. Il default è collaborators, coupons, commissions, materials, contracts;
  - **`sales` non è tra le checkbox.**
- Elimina (non sé stessi).
- Tabella "Attività recenti": audit log degli ultimi 200 eventi, ne mostra 100.

---

## 3. Endpoint API

Chiamo "admin" ogni ruolo diverso da `partner` (`lib/auth.ts` L122-126). Il permesso si verifica con `requireAdminPermission(p)`. Su tutti i POST, PATCH e DELETE sotto `/api/*` agisce anche il controllo CSRF di `proxy.ts` (dettagli al punto 4).

**Autenticazione**

| Metodo e path | Chi | Cosa fa ed effetti |
|---|---|---|
| POST `/api/auth/login` | pubblico | bcrypt; crea la sessione; scrive `users.lastLoginAt`; audit `auth.login` (con IP e remember); rate limit in memoria |
| POST `/api/auth/logout` | chiunque | cancella la riga di sessione e azzera il cookie |
| GET `/api/auth/me` | sessione | restituisce l'utente; 401 se non loggato, 503 se il DB non risponde |
| POST `/api/auth/password` | loggato | verifica la password attuale, applica la policy, hash bcrypt(12), `deleteOtherSessions` |
| POST `/api/auth/profile` | solo partner | cambia email (unica) e/o password con la password attuale; audit `partner_profile.updated`; `deleteOtherSessions`. **Non aggiorna `collaborators.email`** |
| POST `/api/auth/forgot-password` | pubblico | risposta sempre uguale; con `after()` fa lookup utente attivo FOR UPDATE, massimo 3 audit `auth.recovery_requested`/ora per utente, poi invia l'email SMTP |
| POST `/api/auth/reset-password` | pubblico | valida il token HMAC, blocca l'utente FOR UPDATE, nuovo hash, cancella **tutte** le sessioni, audit `auth.password_recovered` |

**Portale**

| Metodo e path | Chi | Cosa fa ed effetti |
|---|---|---|
| GET `/api/portal/data` | loggato | **Effetto collaterale:** `renewTacitContracts()` più ricalcolo delle commissioni dei collaboratori rinnovati a ogni chiamata. Admin: tutti i dataset filtrati per permesso (sales, commissions e leads con limite 500; audit 200 solo per admin_users). `?collaboratorId` solo per super_admin (anteprima). Partner: payload ridotto (dettagli al punto 5.11) |
| GET `/api/portal/woocommerce-products` | partner attivo con `services` (o permessi vuoti), oppure super_admin | catalogo WooCommerce (cache 30 minuti) |
| POST `/api/leads` | partner (proprio collaboratore) o super_admin con `collaboratorId` | crea il lead, audit `lead.submitted` e `lead.activecampaign` {pending}; con `after()` invia ad ActiveCampaign |
| GET `/api/materials/{id}/download` | partner se `canAccessMaterial`; admin con `materials` | stream del file da `private_files` (fallback su disco) |
| GET `/api/contracts/{id}/signed-file` | partner proprietario del contratto; admin con `contracts` | stream del PDF |

**Amministrazione**

| Metodo e path | Permesso | Cosa fa ed effetti |
|---|---|---|
| POST `/api/admin/collaborators` | `collaborators` | crea/aggiorna con validazioni e controllo di ciclo gerarchico; aggiorna name/email/status degli `users` collegati; audit; se il padre cambia, `recalculateNetworkCommissionsFromSource` |
| DELETE `/api/admin/collaborators?id=[&action=delete]` | `collaborators` | default: sospende collaboratore e utenti. Con delete: blocca se esistono dipendenze (409 con il dettaglio), altrimenti toglie l'id da `materials.collaboratorIds`, cancella gli utenti e il collaboratore |
| POST `/api/admin/partner-users` | `collaborators` | crea/aggiorna l'utente partner (email = email del collaboratore, `permissions` = `portalPermissions` copiati); cancella le sessioni se cambia password o se sospeso |
| POST `/api/admin/commissions` | `commissions` | crea/modifica una commissione manuale (`isManual=true` sempre), audit |
| PATCH `/api/admin/commissions` | `commissions` | massivo (≤200): `approve` pending→payable, `mark_paid` payable→paid |
| DELETE `/api/admin/commissions?id=` | `commissions` | soft delete (cancelled, deletedAt); 409 se `paid` |
| POST `/api/admin/commissions/recalculate` | `commissions` | `recalculateHistoricalCouponCommissions` in una transazione |
| POST `/api/admin/subscription-attributions` | `commissions` | anteprima e conferma: legge subscription e ordine da WooCommerce, scrive i meta `_consulens_commission_attribution` (PUT subscription), audit, eventuale `processWooOrder` |
| POST `/api/admin/contracts` (multipart) | `contracts` | salva il contratto e il PDF in `private_files`, audit, ricalcola collaboratore e rete, rinnovo tacito |
| DELETE `/api/admin/contracts?id=` | `contracts` | **hard delete**, cancella il file, ricalcola |
| POST `/api/admin/contracts/analyze` | `contracts` | invia il PDF a OpenAI; audit `contract.analysis_previewed`; nessun'altra scrittura |
| POST `/api/admin/payout-rules` | `contracts` | crea/aggiorna (azzera gli altri `isDefault`); ricalcolo per tutti i collaboratori con contratti su quella regola |
| DELETE `/api/admin/payout-rules?id=` | `contracts` | disattiva (isActive=false, isDefault=false) e ricalcola. **Effetto: le commissioni pending automatiche collegate vengono annullate** |
| POST `/api/admin/coupons` | `coupons` | salva il coupon e le assegnazioni, poi crea/aggiorna su WooCommerce e/o Stripe; disattiva le piattaforme rimosse; audit; `recalculateCouponCommissions`; 207 se c'è un errore parziale |
| DELETE `/api/admin/coupons?id=[&action=delete]` | `coupons` | default: disattiva ovunque. Con delete: bloccato se ci sono vendite, lead o utilizzi esterni; poi DELETE su WooCommerce e disattivazione su Stripe; 502 se una piattaforma fallisce |
| GET `/api/admin/woocommerce-products` | `contracts` o `coupons` | catalogo opzioni WooCommerce |
| GET `/api/admin/partner-campaigns` | `coupons` | campagne, lotti e codici (max 500, filtri plan/usage/batch), partner attivi, operazioni pending |
| POST `/api/admin/partner-campaigns` | `coupons` | `action`: create, batch, sync, refresh, activate, revoke, recover, manage (dettagli al punto 5.9) |
| GET/POST `/api/admin/partner-campaigns/deliveries` | `coupons` | GET: elenco consegne o export CSV; POST `create` / `advance` |
| GET `/api/admin/partner-campaigns/export` | `coupons` | CSV in inglese degli acquisti di prova |
| GET/POST `/api/admin/partner-credits` | `coupons` | GET: report crediti; POST: refresh di un lotto per chiamata, con cursore |
| GET `/api/admin/leads?id=` | `leads` | ultimo stato ActiveCampaign (dall'audit log) |
| POST `/api/admin/leads` | `leads` | aggiorna stato e note admin, audit |
| POST `/api/admin/materials` (multipart) | `materials` | crea/aggiorna con file o link; cancella il file sostituito |
| DELETE `/api/admin/materials?id=` | `materials` | soft delete più cancellazione fisica del file |
| GET `/api/admin/integrations[?test=1]` | `integrations` | configurazione; con test=1 riepilogo WooCommerce/Stripe e ultimi 20 webhook |
| POST `/api/admin/integrations` {scope} | `all` richiede `integrations`; `coupons`/`collaborators` richiedono lo stesso permesso; `sales` richiede `sales` o `commissions` | sincronizzazione; lock in memoria `activeSyncScope`; audit `integration.synchronized` |
| POST/DELETE `/api/admin/users` | solo super_admin | gestione admin con advisory lock `consulens_admin_user_management`, ri-verifica dell'attore, cancellazione delle sessioni del target |

**Job e webhook**

| Metodo e path | Chi | Cosa fa ed effetti |
|---|---|---|
| POST `/api/jobs/monthly-payments` | `Authorization: Bearer CRON_SECRET` (≥32 caratteri, confronto `timingSafeEqual`) | `settleMonthlyCommissions(true)` |
| POST `/api/webhooks/woocommerce` | firma HMAC | ordini e coupon (dettagli al punto 5.13) |
| POST `/api/webhooks/stripe` | firma Stripe | checkout, invoice.paid, charge.refunded |

---

## 4. Ruoli, permessi, sessioni e login

**Ruoli** (`users.role`): `super_admin`, `admin`, `accounting`, `support`, `partner`. I ruoli assegnabili sono in `lib/admin-user-policy.ts` L1. `admin`, `accounting` e `support` si differenziano **solo** per l'array `permissions`: il ruolo in sé è un'etichetta. Non ci si può togliere il ruolo super_admin né sospendere il proprio account (L7).

**Permessi admin** (`lib/auth.ts` L128): `collaborators`, `leads`, `coupons`, `sales`, `commissions`, `materials`, `contracts`, `integrations`, `admin_users`.
- `hasAdminPermission` (L131-134): `admin_users` vale solo per super_admin; `"*"` o super_admin concedono tutto il resto.
- I super_admin salvano `permissions=["*"]` (`admin/users` L64).
- La stessa logica è duplicata in `page.tsx` `canAdmin` (L167-170).

Dove è applicato ciascun permesso admin:
- `collaborators`: `admin/collaborators`, `admin/partner-users`, sync dei collaboratori.
- `leads`: `admin/leads`.
- `coupons`: `admin/coupons`, tutte le route `partner-campaigns*`, `partner-credits`, `woocommerce-products` (insieme a contracts), sync dei coupon.
- `sales`: solo la sync `scope=sales` e la visibilità dei dataset in `portal/data`. **Non è assegnabile dalla UI.**
- `commissions`: `admin/commissions*`, `subscription-attributions`, sync sales; dà visibilità anche su contratti e regole payout.
- `contracts`: `admin/contracts*`, `payout-rules`, download del PDF firmato lato admin, catalogo prodotti.
- `materials`: `admin/materials`, download materiali lato admin.
- `integrations`: `admin/integrations` (GET e POST `all`).
- `admin_users`: `admin/users` (`requireSuperAdmin`), più users e auditLogs in `portal/data`.
- Visibilità dei dataset in `portal/data`: L153-176.
- Anteprima `viewAs` e lead "a nome di": solo super_admin (`portal/data` L110; `leads` L22).

**`portalPermissions` dei partner** (`admin/collaborators/route.ts` L11): `dashboard`, `leads`, `commissions`, `services`, `materials`, `contracts`, `network`. Ne serve almeno uno al salvataggio (L65). Dove sono applicati:
- **Lato server solo due:** `leads` (`api/leads` L25) e `services` (`portal/woocommerce-products` L16). In entrambi i casi l'array vuoto vale "tutto consentito".
- **Solo lato UI:** filtro delle tab (page.tsx L2669-2671) e `commissions` per i KPI del cruscotto (L517).
- **Non applicati lato server:**
  - `portal/data` restituisce sempre tutto;
  - il download materiali non controlla `materials`;
  - il PDF del contratto non controlla `contracts`;
  - `network` non è controllato.
- `users.permissions` del partner viene copiato alla creazione dell'accesso e poi non viene mai usato né riallineato.

**Sessione** (`lib/auth.ts`)
- Cookie `__Host-consulens_session` in produzione, `consulens_session` in sviluppo (L9). Attributi: httpOnly, Secure in produzione, SameSite=Lax, path `/`, priority high.
- Token di 32 byte casuali in base64url. Nel DB va solo lo `sha256` hex, insieme a IP (primo `x-forwarded-for`) e user-agent (L31-55).
- Durata: 12 ore senza "Ricordami", con cookie di sessione del browser. Con "Ricordami": 30 giorni e cookie persistente con `expires` (L10-11, L53).
- Nessun rinnovo a scorrimento. A ogni login vengono cancellate le sessioni già scadute di quell'utente.
- `getCurrentUser` richiede sessione non scaduta **e** `users.status='active'`. Se il DB non risponde lancia `DatabaseUnavailableError`, che diventa un 503.

**Revoca delle sessioni**
- Cambio password e cambio profilo: tutte le altre sessioni.
- Reset password: tutte.
- Modifica di un admin da parte del super_admin: tutte quelle del target; se il target è lui stesso, solo le altre.
- Partner user con nuova password o sospeso: tutte.
- Sospensione del collaboratore: imposta `users.status=suspended`, che invalida di fatto le sessioni.

**Login** (`app/api/auth/login/route.ts`)
- Email normalizzata in minuscolo.
- Rate limit in memoria su finestra di 15 minuti: 5 fallimenti per identità, 30 per IP (L10-46), con 429.
- Messaggio 401 generico.
- Alla riuscita: azzera i contatori, aggiorna `lastLoginAt`, scrive l'audit.

**Recupero password**
- Rate limit in memoria su un'ora (`lib/recovery-rate-limit.ts`, tetto di 5000 chiavi): forgot 10/IP e 3/email; reset 15/IP. In più un massimo globale di 3 invii in coda (`queued`).
- Formato del token (`lib/password-recovery-token.ts`): `{userId-uuid}.{scadenza in ms, 13 cifre}.{random 32B b64url}.{firma HMAC-SHA256 b64url}`.
- La firma copre `JSON.stringify(["consulens.password-reset.v1", body, email, passwordHash])` con chiave `AUTH_SECRET` (≥32 caratteri).
- Validità 20 minuti, rifiutato se la scadenza supera ora + 20 minuti.
- **Monouso implicito:** cambiando l'hash della password, la firma non è più valida.
- Policy della nuova password: ≥12 caratteri, ≤72 byte UTF-8, minuscola, maiuscola, cifra, simbolo (L25-27).
- Email (`lib/recovery-mail.ts`): link `{APP_URL}/reimposta-password#token=...`, con il token nel fragment.

**CSRF e limiti di dimensione** (`proxy.ts`, su `/api/:path*`)
- Per i metodi non sicuri: se `sec-fetch-site` è presente deve essere `same-origin` o `none`; l'host di Origin o Referer deve coincidere con `x-forwarded-host` o `host`.
- **Se mancano sia Origin sia Referer la richiesta passa.**
- I webhook sono esenti.
- Limite sul `content-length`: materiali 27 MB, contratti e analisi 22 MB, webhook 2 MB, resto 1 MB, con 413.

**Header di sicurezza** (`next.config.ts`)
- CSP self (`unsafe-inline` per script e stili), frame-ancestors none, HSTS in produzione, X-Frame-Options DENY, COOP/CORP same-origin, Permissions-Policy.
- `Cache-Control: no-store` su `/api/*`.
- Build `standalone` che esclude `storage/` e `.env*`.

---

## 5. Regole di business da preservare esattamente

### 5.1 Acquisizione della vendita e attribuzione (`lib/integrations/sales.ts`)

**Ordine WooCommerce** (`processWooOrder`, L605-650)
1. Legge l'attribuzione manuale dall'ordine con `orderManualAttribution`.
   - Se manca e la vendita esistente ne aveva una, la recupera dall'`externalPayload` salvato. Questo richiede esattamente 1 voce in `subscriptionAttributions`, altrimenti errore (L609-618).
   - Gli ID collaboratore indicati devono esistere tutti (L619-623).
2. Raccoglie i codici con `wooAttributionCodes`: coupon_lines dell'ordine più `couponCode` ereditati dagli abbonamenti, tutto in maiuscolo.
   - Coupon validi: `isAffiliate=true` con un owner assegnato (`couponByCode`, L61-66).
3. Errori senza attribuzione manuale:
   - coupon di owner diversi (L630);
   - più di un coupon in presenza di attribuzioni di abbonamento (L631).
4. Senza coupon e senza attribuzione manuale l'ordine viene ignorato (ritorna null).
5. Valori salvati:
   - `collaboratorId` = principale manuale, oppure owner del coupon;
   - `grossTotal` = total + discount_total;
   - `netTotal` = `order.total` (IVA e spedizione **incluse**);
   - `isRecurring` vero se c'è il meta `_subscription_renewal` oppure un'attribuzione con `firstOrderId` diverso dall'ordine;
   - `paidAt` = `date_paid_gmt` + "Z";
   - payload compatto (`compactWooSalePayload`, L36-51): date, `commissionPeriods`, `subscriptionAttributions`, `manualCommissionAttribution`, line_items (name, product_id, variation_id, quantity, total).

**`upsertSale`** (L84-140)
- Upsert su `(platform, externalId)`.
- Per WooCommerce preserva i periodi già noti con `preserveKnownPeriods` (`subscription-attribution.ts` L58-69).
- Se cambia il collaboratore: rettifica/annulla le commissioni automatiche precedenti con riferimento `reattribution:{platform}:{ext}:{old}:{new|none}:{beneficiary}` (L124-136).
- Poi esegue `calculateCommission`.

**Data di competenza** (`saleReferenceDate`, L149-157): `paidAt`, poi `date_paid_gmt`, poi `date_created_gmt` (WooCommerce) oppure `payload.created` (Stripe), poi `createdAt`.

**Stripe**
- `processStripeCheckoutSession` (L683-702):
  - coupon trovato tramite `couponPlatformLinks.externalPromotionCodeId`, altrimenti per codice;
  - gross = `amount_subtotal/100`, net = `amount_total/100`, stato = `payment_status`;
  - `isRecurring=false`; `paidAt` = created se pagato.
- `processStripeInvoice` (L704-743):
  - solo `billing_reason==="subscription_cycle"`;
  - legge la subscription con `discounts.promotion_code`;
  - se manca il coupon usa quello della vendita d'origine con la stessa subscription (L717-725);
  - `isRecurring=true`; stato `paid` o lo stato della fattura.
- `processStripeEvent` (L775-793): `checkout.session.*` (rilegge la sessione), `invoice.paid`, `charge.refunded`.

### 5.2 Motore di calcolo delle commissioni

**Pagabilità e annullamenti** (`calculateCommission`, L477-514)
- Serve un `collaboratorId` più un coupon oppure un'attribuzione manuale.
- Stati pagabili: WooCommerce `processing`/`completed`; Stripe `paid`/`complete`/`succeeded` (L480-482).
- Se non pagabile:
  - stati `refunded`, `cancelled`, `failed`, `trash`: rettifica completa di ogni commissione automatica, con riferimento `{platform}:{ext}:{status}:{beneficiary}`;
  - altri stati (pending, on-hold…): pending **e payable** automatiche diventano `cancelled` (L497-500).

**Beneficiari**
- Con attribuzione manuale: commissioni di rete solo ai `networkCollaboratorIds`, **senza gerarchia**, più la diretta al principale (L504-508).
- Con coupon: `couponBeneficiaries` (`coupon-beneficiaries.ts`):
  - senza assegnazioni: solo il principale;
  - `payoutMode==="all"`: tutti gli assegnati;
  - altrimenti solo chi ha `receivesCommission`.
  - "Diretto" significa che il principale è incluso; "rete" sono tutti gli altri.
  - Le commissioni di rete vanno alla **catena dei padri del principale** (con protezione dai cicli) più gli altri beneficiari (L511-513).

**Origine del cliente** (lead o diretto)
- Con attribuzione manuale: `customerOrigin` dell'attribuzione.
- Con coupon: `resolveCouponType(code, couponType)`, cioè `SEGNALAZIONE*`/`SEGNALAZIONI*` diventa sempre lead, altrimenti il `couponType` salvato (`affiliate-coupons.ts` L15-20).
- Altrimenti `direct`.
- `orderManualAttribution` forza lead se un coupon dell'ordine inizia con `segnalazioni` (regex `/^segnalazioni/i`, L24).

**Commissione diretta** (`calculateCommissionForBeneficiary`, L319-475)
- Salta se l'esistente è soft-deleted, `payable`, `paid` o manuale (L323).
- Contratto: tra quelli del beneficiario con stato `signed_active` **o `expired`** e `startsAt ≤ competenza ≤ expiresAt` (null = aperto), si prende quello con `startsAt` più recente (L326-331).
- Annullamento della pending esistente (con motivo) se:
  - non c'è contratto o regola;
  - la regola è inattiva;
  - la regola non è "product", la vendita è ricorrente e `!appliesToRenewals`.
- Calcolo per tipo:
  - `fixed`: `amount` (sul ricorrente `configuration.renewalValue ?? amount`), forfettario per vendita, quantità ignorata (L349-351);
  - `percentage`: `netTotal × pct/100`, con `renewalValue` sul ricorrente (L352-355);
  - `product` (solo WooCommerce; su Stripe non produce commissione), riga per riga:
    - **match della regola** in ordine di priorità: (a) regola `billingMode==="automatic"` del prodotto che contiene la variante in `billingVariants`; (b) regola con `wooVariationId` esatto; (c) regola a livello prodotto senza variante e non automatica (L370-379);
    - quantità = max(1, qty);
    - importi: iniziale `leadAmount`/`directAmount` secondo l'origine; rinnovo `renewalLeadAmount`/`renewalDirectAmount`, con fallback all'iniziale;
    - fase dal `commissionPeriod`; righe in fase "renewal" saltate se `!appliesToRenewals`;
    - **formula riga** (L394-396): percentuale = `line.total × base/100`; fisso = `(billingMonths ? base × billingMonths/12 : base) × quantity`;
    - nel breakdown, per ogni riga: fase, sorgente del periodo, date, billing.
- Il totale deve essere finito e > 0, altrimenti si annulla la pending.
- Scrittura: `status="pending"` (il ramo `preservedStatus` alle L430-432 è di fatto codice morto).
- Snapshot della regola: name, tipo, amount, pct, appliesToRenewals, renewalValue, `paymentPhase`, `commissionType:"direct"`, `couponPrimaryCollaboratorId`, `productBreakdown`.
- Upsert su `(saleId, beneficiaryId)` con `setWhere`: solo righe non manuali, non cancellate, in stato pending/cancelled (L452-474).

**Commissione di rete** (`calculateNetworkCommissions`, L242-317)
- Solo WooCommerce e **solo regole `product`**: con fixed o percentage la pending viene annullata.
- Stesso match di regola e stessa formula, con gli importi `networkLeadAmount`/`networkDirectAmount` (rinnovo `renewalNetwork*`, con fallback).
- Le righe con importo unitario ≤ 0 sono escluse.
- Snapshot `commissionType:"network"` con `sourceCollaboratorId`; reason "Retrocessione rete da {nome}".
- Stesse protezioni di upsert della diretta.

**Periodi** (`commission-period.ts`)
- I `contexts` (`consulens_commission_periods` del connettore) si cercano per productId+variationId.
  - Più di un match: errore.
  - Date non ISO-Z valide, `periodAt < startedAt` oppure mesi fuori da {1,3,12}: errore.
- Anniversario = `startedAt` + 1 anno, con il giorno limitato alla fine del mese (29/02 → 28/02).
  - `periodAt < anniversario` → fase "initial", altrimenti "renewal" (L23-28).
  - Quindi le rate mensili e trimestrali del primo anno sono "initial" e pagate anche se la regola esclude i rinnovi.
- Senza contesto, vendita ricorrente con `billingMonths` 1 o 3: errore (L30-32). Altrimenti fase ricorrente→renewal / iniziale→initial (`order_type`).
- `breakdownPhase`: una sola fase oppure `"mixed"`.

**Ricalcoli**
- `recalculateCouponCommissions` (L516-532): per ogni vendita del coupon senza attribuzione manuale riallinea `collaboratorId` all'owner, annulla le pending automatiche, ricalcola.
- `recalculateCollaboratorCommissions` (L534-545): vendite di cui il collaboratore è owner, o è nella rete manuale, o ha coupon assegnati; annulla le sue pending automatiche; ricalcola.
- `recalculateNetworkCommissionsForCollaborator` (L547-574): vendite dei discendenti; annulla le pending di rete (qui **manca** il filtro `isManual=false`).
- `recalculateNetworkCommissionsFromSource` (L576-603): vendite del collaboratore e dei suoi discendenti.
- `recalculateHistoricalCouponCommissions` (L903-922): transazione con `AsyncLocalStorage` (L898-901). Blocca FOR UPDATE le automatiche pending/payable/cancelled, le porta **tutte** a `cancelled` (quindi le payable tornano pending dopo il ricalcolo) e scrive l'audit `commission.coupon_recalculated` con prima e dopo. Le pagate e le manuali sono conservate.

**Cosa scatena un ricalcolo**
- Salvataggio di un coupon.
- Salvataggio o cancellazione di un contratto.
- Salvataggio o disattivazione di una regola payout.
- Cambio del padre di un collaboratore.
- Rinnovo tacito.
- Sync dei collaboratori (per i coupon collegati).

### 5.3 Rimborsi e rettifiche (`reconcileRefundedCommission`, L165-240)
- Ignorata se la commissione è assente, cancellata, già `cancelled` o manuale.
- Rapporti limitati a [0,1]. La base è `ruleSnapshot.originalCommissionAmount ?? amount`.
- Commissione **pagata**:
  - si crea una nuova commissione negativa `-(originale × deltaRatio)`, con `status pending`, `isManual=true` e **`saleId` nullo**;
  - snapshot: `paymentPhase:"adjustment"`, `reversalOf`, `reversalReference`, `refundRatio`;
  - idempotenza garantita da `reversalReference` per beneficiario (L184-190);
  - audit `commission.refund_adjustment_created`.
- Commissione **non pagata**:
  - rimborso totale: diventa `cancelled` conservando l'importo;
  - parziale: importo `originale × (1 - rapporto)`, stato `pending`, reason "Da riesaminare";
  - audit `commission.cancelled_after_refund` o `commission.reopened_after_partial_refund`.
- Stripe `charge.refunded` (L745-773):
  - la vendita si trova per id fattura o per `payload.payment_intent`;
  - stato vendita `refunded` o `partially_refunded`;
  - rapporto cumulativo = `amount_refunded/amount`, delta calcolato da `previous_attributes`, riferimento = `event.id`.
- WooCommerce: si gestisce solo lo stato dell'ordine (refunded/cancelled…). I rimborsi parziali WooCommerce **non** sono gestiti.

### 5.4 Ciclo di vita delle commissioni (admin)
- Stati: `pending` → `payable` (approvazione) → `paid` (pagamento registrato), oppure `cancelled`.
- Commissione manuale (`admin/commissions` L29-113):
  - importo ≠ 0 (negativo ammesso), valuta di 3 lettere;
  - `paid` richiede data e riferimento; la data `YYYY-MM-DD` diventa `T12:00:00Z`;
  - se si collega una vendita e il beneficiario ha una commissione soft-deleted su quella vendita, la si riusa;
  - ogni modifica imposta `isManual=true`, che la protegge dai ricalcoli.
- PATCH massivo (L115-181):
  - transizione rigida pending→payable o payable→paid;
  - fino a 200 ID; 409 se nessuno è idoneo;
  - restituisce `updated`/`skipped`.
- DELETE: soft delete, vietato su `paid` ("Registra una rettifica a storno").

### 5.5 Periodi commissione e pagamenti mensili
- Finestra (`lib/monthly-payment-policy.ts`), in fuso Europe/Rome:
  - dal giorno 10 il mese di riferimento è quello corrente e sono idonee le competenze dei mesi precedenti;
  - prima del 10 lo stesso, con un mese di ritardo;
  - `scheduledDate` = `{YYYY-MM}-10`.
- `settleMonthlyCommissions` (`lib/monthly-payments.ts`):
  - **un solo beneficiario**, da `MONTHLY_PAID_COLLABORATOR_ID` (UUID);
  - righe `payable` non cancellate, bloccate FOR UPDATE solo sulle commissioni;
  - competenza = `saleReferenceDate`, oppure `createdAt` per le manuali;
  - in modalità apply: `paid`, `paidAt=now`, `paymentReference=AUTO-MENSILE-{scheduledDate}`, nota fissa "Nessun trasferimento di denaro eseguito";
  - audit `commission.monthly_marked_paid` scritto solo se esistono commissioni idonee.
- Pianificazione: cron esterno giornaliero (documentato alle 12:00 UTC) verso la route oppure lo script con `--apply`.

### 5.6 Attribuzione degli abbonamenti (`admin/subscription-attributions/route.ts` e `subscription-attribution.ts`)
- `parseManualAttribution`: UUID validi, al massimo 30 di rete, deduplicati e ordinati, senza il principale; origine `lead` o `direct`.
- Collaboratori selezionati obbligatoriamente attivi.
- `validateSubscriptionPair`:
  - `subscription.parent_id === order.id`;
  - mesi da `billing_period`/`billing_interval` in {1,3,12};
  - ogni riga dell'abbonamento presente nell'ordine.
- Modalità coupon: esattamente un coupon affiliato con owner tra i codici dell'ordine. Un codice lead forza l'origine lead (anche in manuale).
- Conflitti con 409:
  - attribuzione manuale diversa già presente nel meta;
  - binding coupon diverso;
  - primo ordine già attribuito ad altro principale;
  - beneficiari già registrati non inclusi nella selezione.
- Due fasi: anteprima con `revision` = sha256 di (previous, primaryId, manual, couponCode, subscriptionId, firstOrderId); la conferma richiede la stessa `revision`.
- Scrittura: PUT subscription con meta `_consulens_commission_attribution` = {firstOrderId, couponCode, version 1|2, manualAttribution?}, poi rilettura e verifica.
- In modalità manuale: `processWooOrder` del primo ordine con periodi sintetici (`startedAt=periodAt=date_created`). Un eventuale errore diventa un `warning`.
- Throttle in memoria: flag `busy` e 2 secondi tra le richieste; attese di 1,8 s tra le chiamate WooCommerce.

### 5.7 Report crediti partner (`lib/partner-credit-report*.ts`, `admin/partner-credits`)
- Sorgente: `partner_campaign_codes.snapshot`, popolato dal plugin WooCommerce.
- Campi in centesimi `creditGranted/Used/Reserved/Remaining/AvailableCents`. Valori non numerici valgono 0, i negativi sono portati a 0.
- Filtro base:
  - partner con **nome ILIKE `%revolut%`**;
  - almeno uno fra granted, used, reserved > 0;
  - ricerca su nome, email, label o customerId;
  - stati: `remaining` > 0, `available` > 0, `reserved` > 0, `exhausted` remaining = 0, `all`.
- Pagina da 25, ordinata per `updatedAt` decrescente.
- Totali con conteggio di clienti distinti (`customerId`, poi `trialOrderId`, poi code id).
- Refresh: un lotto `synced` per chiamata, cursore = id lotto in ordine crescente, `hasMore`.

### 5.8 Piani e consegne Revolut (`lib/revolut-*.ts`)
- Piani `standard`, `plus`, `premium`, `metal`, `ultra` con prefissi S, L, P, M, U.
- Livello beneficio: standard e plus → `base`; gli altri → `premium`.
- Allocazione: interi ≥ 0 per i 5 piani, totale ≥ 1.
- `nextRevolutChunk`: primo piano in ordine fisso ancora incompleto, blocco = min(500, rimanenti).
- `advanceDelivery`:
  - advisory lock `hashtext(campaignId)`;
  - campagna attiva, nessuna operazione pending, lotti della consegna attivi;
  - genera un blocco come nuovo lotto `"{name} · {plan} · a–b"` (`rawCode` salvato), audit `campaign.delivery_chunk_generated`;
  - se non c'è più nulla da generare, sincronizza il primo lotto non `synced`.
  - Completata quando generati = sincronizzati = totale per piano (`deliveryProgress`).
- Creazione consegna idempotente: id UUID generato dal client; se l'id esiste con parametri identici è ok, altrimenti errore.
- Export CSV: solo a consegna completa, campagna attiva, tutti i codici presenti e attivi; ordinato per piano; intestazioni `Revolut plan,Revolut code`, BOM UTF-8, CRLF.

### 5.9 Campagne partner (`lib/partner-campaigns.ts`, `lib/partner-campaign-management.ts`, route `partner-campaigns`)
- Config campagna: tre prodotti prova distinti, `openingProductId`, almeno un `annualProductIds`, tutti interi positivi distinti, al massimo 104.
- Codici:
  - formato `REV-{prefisso}{6 caratteri}` dall'alfabeto `ABCDEFGHJKLMNPQRSTUVWXYZ23456789` (`byte & 31`);
  - prefisso dal piano, oppure B/M per i lotti legacy per tier;
  - digest = `sha256(upper(trim(code)))`, label = primi 5 + "…" + ultimi 3;
  - formati ammessi in import: `REV-[BSLPMU]` + 6, 10 caratteri, `REV-[BP]-` + 32 hex.
- Lotto: 1-500 codici; il piano è obbligatorio e fissa il tier.
  - Controllo collisioni contro tutto il DB, 5 tentativi.
  - Lock e vincoli: campagna attiva e nessuna operazione pending.
  - La risposta contiene i codici in chiaro una sola volta.
  - `rawCode` resta **salvato in chiaro** nel DB; a WooCommerce arriva solo il digest.
- `sync` (`syncCampaignBatch`, `revolut-deliveries.ts` L18-37):
  - lock, nessuna operazione pending, numero codici = quantity ≤ 500;
  - per i lotti con piano verifica `capabilities.planCodes`/`customerLinks` (plugin ≥ 0.6.0);
  - POST `batches` con config, tier, piano, scadenza, flag attivi e codici {id, digest, tier, expiresAt (override del codice o del lotto), active};
  - richiede `planAware`; `syncStatus` = `synced`, oppure `error` in caso di eccezione.
- `refresh`: GET `batches/{id}`, poi aggiorna lo `snapshot` di ogni codice.
- `activate`: POST `codes/{id}/activate` {activatedAt} e salva trialStart/trialEnd nello snapshot.
- `revoke`: POST `codes/{id}/revoke` e imposta `snapshot.revoked=true`.
- `recover`: CSV di ≤ 500 codici, ognuno deve corrispondere a un digest del lotto, altrimenti nulla viene modificato; salva `rawCode`.
- **Coda di operazioni verso WooCommerce** (`manageCampaign`):
  - scope campaign, batch o code; change edit, enable, disable, delete, restore;
  - **al massimo una operazione pending per campagna**, sotto advisory lock;
  - `revision+1`;
  - edit campagna: nome e config (attribuzione immutabile); lotto e codice: tier (immutabile se c'è il piano), scadenza (il codice prende `expiresOverride=true`), nome lotto ≤ 180 o nota codice ≤ 500;
  - delete = `deletedAt` + inattivo; restore = `deletedAt` nullo e **inattivo**;
  - l'operazione viene salvata come pending prima della chiamata POST `manage` {operationId, scope, id, campaignId, values};
  - errore HTTP 400/409/422: `failed`; altri errori: resta `pending` (UI "Riprova" con `operationId`);
  - successo: applica il payload all'entità locale, operazione `done`, audit `campaign.{scope}.{action}`.
- Stato codice in UI (`codeStatus`): Revocato > Rimborsato > Convertito (`annualPaid`) > Prova terminata > Prova attivata > Richiesto > Scaduto > Disponibile.
- Export acquisti (`partner-trial-export.ts`):
  - codici usati (`trialOrderId` intero positivo) con `trialPaid` vero o stato ordine processing/completed; esclude `trialPaid===false`;
  - richiede `rawCode`, nome, cognome, email e regime (forfettario, semplificato, ordinario mappati in inglese);
  - protezione da formula injection (prefisso `'`), BOM, CRLF.

### 5.10 Policy dei coupon verso WooCommerce e Stripe (`admin/coupons/route.ts`, `woo-coupon-policy.ts`)
- Validazioni:
  - codice `^[A-Z0-9][A-Z0-9._-]*$`, ≤ 120, unico, immutabile;
  - owner attivo; beneficiari attivi e compresi tra gli associati (`all` = tutti);
  - sconto % ≤ 100; in modalità product: solo percentuale, solo WooCommerce, 0,01-100 per prodotto, ≤ 500 prodotti;
  - inclusi ed esclusi disgiunti;
  - scadenza futura salvata come `T23:59:59.999Z`.
- `affiliateKind` = `{ownerType}_contatto` se il codice combacia con `/^SEGNALAZION(?:E|I).*10$/`, altrimenti `{ownerType}_cliente` (L66-68).
- `productScope` salvato con `managedBy:"portal"`, i parametri di sconto e `renewalStartAfterMonths` (12 se `all_renewals`, altrimenti 0).
- **WooCommerce**: POST o PUT coupon con:
  - `discount_type` percent/fixed_cart;
  - `amount` = valore globale, oppure il massimo degli sconti per prodotto;
  - description "Coupon partner {owner}", `date_expires`, `usage_limit`, product_ids ed excluded;
  - meta: `_consulens_coupon_policy` (JSON v1: couponId, discountType, mode, initial{amount,products}, renewal{enabled, startsAfterMonths:12, amount, products}, productIds, excluded), `_consulens_managed_by=portal`, `_consulens_coupon_id`, `_consulens_schema_version=1`;
  - meta CCM legacy (L217-231): `_ccm_collaborator_user_id`, `_ccm_coupon_kind`, `_ccm_coupon_type`, `_ccm_is_active`, `_ccm_default_discount_percent`, `_ccm_product_discount_percents`, `_ccm_initial_*`, `_ccm_discount_phase` (`first_year_then_renewal` oppure `first_payment`), `_ccm_renewal_start_after_months`, `_ccm_keep_on_renewals`, `_ccm_recurring_*`, `_ccm_renewal_*`.
- **Anteprima della policy** (`previewWooCouponPolicy`): anniversario come sopra; fase initial o renewal; esclusi e inclusi su product/variation id; override per variante, poi per prodotto, poi 0. Uno 0 è voluto e non ricade sul valore del padre.
- **Stripe**: crea coupon (`percent_off`, oppure `amount_off` in centesimi con valuta) con durata `repeating` per 12 mesi se `all_renewals`, altrimenti `once`; `applies_to.products`; metadata `consulens_coupon_id`, `consulens_affiliate=1`, `collaborator_id`, `affiliate_kind`, `wordpress_user_id`, `coupon_type`, `initial/renewal_discount_amount`, `renewal_start_after_months`, `renewal_discount_type`.
  - Poi crea il promotion code con `promotion:{type:"coupon"}`.
  - In modifica: nuovo coupon, disattivazione del vecchio promotion code, nuovo promotion code con lo stesso codice, con rollback in caso di errore (`stripe.ts` L83-114).
  - Lo sconto rinnovi dal 13° mese **non è applicato** su Stripe (nota UI L2141).
- Link per piattaforma: `couponPlatformLinks` con stato `synced`/`error`, `lastError`, snapshot. Piattaforme rimosse: coupon WooCommerce scaduto (`date_expires` = ieri), promo Stripe disattivata, link cancellato.
- Disattivazione: come sopra più `coupons.isActive=false`.
- Eliminazione definitiva: bloccata se ci sono vendite, lead o `usage_count`/`times_redeemed` > 0 negli snapshot.
- **Import da WooCommerce/Stripe** (`sync-coupons.ts`, `affiliate-coupons.ts`):
  - affiliato se ha meta `_ccm_coupon_kind`, una chiave owner (`_ccm_collaborator_user_id`, `_ccm_partner_user_id`, `collaborator_owner`, `partner_owner`, `code_owner`, `affiliato_owner`, `influencer_owner`), `tipo_di_retrocessione`, oppure è portal-managed;
  - i coupon **portal-managed** (owner assegnato o `managedBy=portal`) non vengono sovrascritti: si aggiornano solo link e snapshot (L68-72).
- **Sync collaboratori** (`sync-collaborators.ts`):
  - parte dai coupon affiliati senza owner e non portal-managed, raggruppati per WP user id;
  - collaboratore trovato per `externalWpUserId`, altrimenti cliente WooCommerce, poi per email (errore se l'email è legata a un altro WP user);
  - tipo da `affiliateKind`: influencer > affiliate > partner;
  - collega i coupon (owner + `couponCollaborators` con `receivesCommission=true`) e ricalcola.

### 5.11 Analisi contratti con OpenAI (`contracts/analyze`, `lib/contracts-analysis.ts`)
- PDF caricato (≤ 20 MB, magic `%PDF-`) oppure il PDF del contratto salvato.
- Chiamata OpenAI con schema JSON stretto: `appliesToRenewals`, `items[]` {serviceKey (enum del catalogo servizi), planLabel, valueMode, 8 importi nullable, confidence, evidence}, `warnings`. Il prompt è alle L61-73.
- Normalizzazione: chiavi di servizio sconosciute scartate; planLabel ≤ 160 caratteri, evidence ≤ 500, warnings ≤ 20.
- Espansione: opzioni WooCommerce con lo stesso `serviceKey`, filtrate per token del piano (start/easy/basic, plus/pro, premium/business) se c'è un match.
  - Importi null → "0"; i rinnovi ricadono sull'iniziale.
  - Avviso se non c'è nessun prodotto corrispondente.
- Il risultato viene applicato solo quando l'admin salva il contratto (nuova regola payout).
- Catalogo servizi (`service-catalog.ts`): 11 definizioni con regole di match sul nome normalizzato più categorie di fallback.
- Catalogo prodotti (`product-catalog.ts`):
  - varianti con attributo "Fatturazione" raggruppate in un'opzione "automatic";
  - mesi da `_subscription_period`/`_interval`, oppure da parole chiave (triennale 36, biennale 24, annuale 12, semestrale 6, trimestrale 3, mensile 1; default 12);
  - le altre varianti come opzioni manuali;
  - cache in memoria di 30 minuti.

### 5.12 Materiali e file privati
- Storage (`lib/private-files.ts`): tabella `private_files` (`key = "{materials|contracts}/{file}"`, contenuto base64).
  - Lettura con fallback su disco (`MATERIAL_STORAGE_DIR`/`CONTRACT_STORAGE_DIR` o `storage/{kind}`).
  - La cancellazione agisce su entrambi.
  - La chiave è validata (solo basename).
- Materiali (`lib/materials.ts`):
  - estensioni ammesse pdf, doc(x), xls(x), ppt(x), zip, png, jpg, jpeg, webp, con verifica dei magic bytes;
  - massimo 25 MB; nome file `{uuid}{ext}`; link solo https;
  - visibilità `canAccessMaterial` (L69-77): attivo e non cancellato; `all`; `selected` contiene l'id; altrimenti `visibility === collaborator.type`;
  - `Content-Disposition` RFC 5987.
- Contratti: solo PDF ≤ 20 MB, nome `{uuid}.pdf`, download `{numero}-firmato.pdf`.
- Partner: `portal/data` nasconde `fileKey` (contratti con `"available"`), `paymentNotes`, `adminNotes`, il `customerName/Email` delle vendite di rete (L68-72), `externalWpUserId` ed `externalWpOwnerId`. Le commissioni restituite sono solo payable o paid.

### 5.13 Webhook: idempotenza e firma
- **WooCommerce** (`webhooks/woocommerce/route.ts`):
  - ping di attivazione: nessuna firma, body ≤ 200 con solo `webhook_id` numerico (form o JSON) → 200;
  - firma: `base64(HMAC-SHA256(rawBody, WOOCOMMERCE_WEBHOOK_SECRET))` confrontata in tempo costante con `X-WC-Webhook-Signature`;
  - id evento = `X-WC-Webhook-Delivery-ID` (**fallback a UUID casuale**, che di fatto annulla l'idempotenza); topic = `X-WC-Webhook-Topic`;
  - `order.*` → `processWooOrder`; `coupon.*` → `syncWooCoupon`; altri topic marcati come processati;
  - errore → 500, così WooCommerce ritenta.
- **Stripe**: header `stripe-signature` con `constructEvent` (`STRIPE_WEBHOOK_SECRET`); 400 se la firma non è valida, 503 se manca la configurazione.
- **Store** (`webhook-store.ts`):
  - insert `processing` con payload ridotto a {id, type, redacted};
  - su conflitto `(platform, externalEventId)` si riprende in carico solo se lo stato è `error` o `received`, oppure `processing` da oltre 10 minuti; altrimenti risposta `duplicate:true`;
  - `processed` o `error` incrementano `attempts` e salvano `lastError`.

### 5.14 Collaboratori, gerarchia e lead
- Validazioni collaboratore: email unica; slug `^[a-z0-9]+(?:-[a-z0-9]+)*$` unico; nessun ciclo nella gerarchia (L33-47).
- Il salvataggio del collaboratore **riscrive name ed email degli utenti collegati** (L96-101) e li sospende se il collaboratore è inattivo.
- Eliminazione bloccata da: subordinati, coupon owner, assegnazioni, contratti, vendite, commissioni, lead, campagne (anche cancellate). L'errore FK 23503 diventa 409.
- Lead (`api/leads`):
  - lunghezze massime: nomi 120, email 320, telefono 60, azienda 180, P.IVA 40, servizio 180, note 5000;
  - email in minuscolo, P.IVA in maiuscolo;
  - coupon lead = primo coupon attivo dell'owner che combacia con `/^SEGNALAZION(?:E|I).*10$/`.

### 5.15 Contratti: rinnovo tacito (`lib/contracts.ts`)
- Candidati: stato `signed_active` o `expired`, `expiresAt ≤ now`, `tacitRenewal=true`.
- Si aggiungono `renewalMonths` (1-120, default 12, giorno limitato a fine mese) fino a superare la data corrente.
- Salto se esiste un altro `signed_active` sovrapposto.
- Update ottimistico sulla vecchia `expiresAt`; stato `signed_active`; storico {previousExpiresAt, newExpiresAt, renewedAt, source:"automatic"}; audit `contract.renewed_automatically`.
- Estensione manuale della scadenza con rinnovo tacito: voce di storico "manual".
- Vincoli in salvataggio (`admin/contracts` L45-74):
  - numero `^[A-Z0-9][A-Z0-9._/-]{1,79}$` unico;
  - scadenza ≥ decorrenza; `expired` richiede la scadenza; il tacito richiede scadenza e ricorrenza;
  - `signed_active` richiede collaboratore attivo e regola payout, senza sovrapposizioni con altri attivi; la regola, se indicata, deve essere attiva;
  - `signedAt` impostato alla prima attivazione o al primo tacito.

### 5.16 Regole payout (`admin/payout-rules`)
- Nome unico (confronto italiano sensibile agli accenti), ≤ 180 caratteri.
- Percentuale ≤ 100, salvata con 4 decimali; importo con 2.
- `appliesToRenewals` su regole non-product richiede `configuration.renewalValue`.
- Righe prodotto:
  - importi ≥ 0, quelli percentuali ≤ 100;
  - automatic richiede varianti {id, label, mesi > 0};
  - target unici: `variation:{id}` o `product:{id}`, con le varianti automatiche espanse;
  - se la regola non si applica ai rinnovi, gli importi rinnovo ricopiano l'iniziale.
- `isDefault` è unico e implica regola attiva.

---

## 6. Integrazioni esterne

**WooCommerce REST** (`WOOCOMMERCE_URL`, `WOOCOMMERCE_CONSUMER_KEY`, `WOOCOMMERCE_CONSUMER_SECRET`)
- Auth Basic `key:secret`, base `{URL}/wp-json/wc/v3/`.
- Coda in memoria (`woocommerce.ts` L83-165): concorrenza 2, ≥ 250 ms tra gli avvii, timeout 20 s.
  - Retry solo sulle letture, 2 tentativi, sugli stati 408, 425, 429, 500, 502, 503, 504.
  - Ritardo: `Retry-After` (massimo 10 s), altrimenti 500 ms × tentativo.
- Chiamate:
  - GET `coupons?page&per_page=100`;
  - GET `orders?orderby=date&order=asc&after=`;
  - GET `products?status=publish`;
  - GET `products/{id}/variations`;
  - GET `orders/{id}`;
  - GET `subscriptions/{id}`;
  - PUT `subscriptions/{id}` (`meta_data`);
  - GET `customers/{id}`;
  - POST `coupons`;
  - PUT `coupons/{id}`;
  - PUT `coupons/{id}` con `date_expires` (disattivazione);
  - DELETE `coupons/{id}?force=true` (404 tollerato);
  - riepilogo con `coupons`/`orders` `per_page=1` e `x-wp-total`.
- Paginazione dagli header `x-wp-totalpages`.
- Campi personalizzati dal connettore negli ordini: `consulens_subscription_attributions`, `consulens_commission_periods`.
- **Plugin campagne** `wc/v3/consulens-campaigns/` (`lib/integrations/partner-campaigns.ts`): senza coda, timeout 20 s. Endpoint:
  - GET `capabilities`;
  - POST `batches`;
  - GET `batches/{id}`;
  - POST `manage`;
  - POST `codes/{id}/activate`;
  - POST `codes/{id}/revoke`;
  - POST `purge` (solo da script).

**Webhook WooCommerce**: `WOOCOMMERCE_WEBHOOK_SECRET`; topic order.* e coupon.* (punto 5.13).

**Stripe** (`STRIPE_SECRET_KEY`, `STRIPE_WEBHOOK_SECRET`; SDK `stripe` ^22, `maxNetworkRetries` 2)
- `promotionCodes.list` (active, expand `data.promotion.coupon`).
- `checkout.sessions.list` (expand `data.discounts.promotion_code`, `created.gte`).
- `invoices.list` (status paid).
- `checkout.sessions.retrieve` e `subscriptions.retrieve` (expand `discounts.promotion_code`).
- `coupons.create`, `promotionCodes.create`/`update`, `coupons.del`.
- `paymentIntents.list` e `balance.retrieve` (diagnostica).
- `webhooks.constructEvent`.

**ActiveCampaign** (`ACTIVECAMPAIGN_API_URL`, `ACTIVECAMPAIGN_API_KEY`)
- URL validato: https, host `*.api-usN.com`, path `/` o `/api/3`.
- Header `Api-Token`, timeout 20 s, `redirect: error`.
- Chiamate:
  - GET `tags?limit=100&offset=` fino a 2000, cercando il tag `leadCollaborazioni` (che non viene mai creato);
  - POST `contact/sync` {firstName, lastName, email, phone?};
  - POST `contactTags`.
- Lo stato dell'invio finisce nell'`after` dell'audit `lead.activecampaign`. Non c'è retry.

**OpenAI** (`OPENAI_API_KEY`, `CONTRACT_ANALYSIS_MODEL`, default codificato `"gpt-6-astra"`)
- POST `https://api.openai.com/v1/responses` con Bearer, `store:false`.
- Input: `input_file` (PDF base64 come data URL, `detail:"high"`) più `input_text` col prompt.
- `text.format` = `json_schema` strict con nome `contract_payout_analysis`.
- Timeout 120 s. Il testo si estrae da `output[].content[].text`.

**SMTP** (`SMTP_HOST`, `SMTP_PORT` 465 o 587, `SMTP_USER`, `SMTP_PASSWORD`, `SMTP_FROM`, `APP_URL` https, `AUTH_SECRET` ≥ 32)
- Nodemailer con secure se la porta è 465, `requireTLS`, TLS ≥ 1.2; timeout 10/10/15 s.
- Unico uso: l'email di recupero password, testo semplice, mittente "Consulens".

**Altre variabili d'ambiente**
- `DATABASE_URL`, `DATABASE_SSL` (`require` o niente). Pool postgres-js: max 5, `prepare:false`, idle 20 s, lifetime 30 minuti (`db/index.ts`).
- `SYNC_SINCE`, `MATERIAL_STORAGE_DIR`, `CONTRACT_STORAGE_DIR`.
- `CRON_SECRET`, `MONTHLY_PAID_COLLABORATOR_ID`: entrambe **assenti da `.env.example`**.
- `BOOTSTRAP_ADMIN_*` (solo script).

---

## 7. Script in `scripts/`

**Ancora necessari dopo la migrazione** (da riscrivere come comandi o job .NET)
- `bootstrap-admin.ts`: crea o aggiorna il super_admin dalle variabili `BOOTSTRAP_ADMIN_*`.
- `reset-admin-password.ts`: CLI interattiva; reset della password di un super_admin attivo, revoca delle sessioni, audit.
- `check-integrations.ts`: stampa configurazione e riepilogo delle connessioni WooCommerce e Stripe.
- `sync-coupons.ts`, `sync-collaborators.ts`, `sync-sales.ts`: le stesse sincronizzazioni dell'endpoint integrazioni, da CLI.
- `monthly-payments.ts`: anteprima o `--apply` della chiusura mensile.

**Diagnostica, utile in transizione**
- `inspect-partner-products.ts`: legge i prodotti 43109-43112, 6641, 34129, 35143.
- `inspect-partner-code.ts`: dato un codice, confronta portale e plugin e mostra la versione del plugin.
- `inspect-recent-partner-codes.ts`: ultimi 8 codici, confronto locale/remoto.
- `audit-subscription-prices.ts`, `verify-subscription-prices.ts`: confrontano i totali degli abbonamenti WooCommerce con `_consulens_subscription_policy`. Possono servire per verificare l'equivalenza dopo la migrazione.
- `audit-historical-commissions.mjs`: audit in sola lettura atteso/effettivo delle commissioni, in CSV e JSON. Riutilizzabile come test di regressione del motore .NET.

**Migrazione dati verso il nuovo stack, una tantum**
- `recover-private-files.ts`: copia i file legacy dal disco a `private_files` (dry-run o `--apply`).

**Correzioni storiche, non da portare**
- `import-legacy-commissions.ts`: importa il registro CCM (`storage/legacy-commissions.json`) come commissioni manuali.
- `create-partner-access-batch.ts`: crea in blocco gli account partner con **password prevedibili** `PartCons{Nome}26!`.
- `purge-test-campaigns.ts`: elimina 2 campagne di test con ID codificati.
- `contract-audit-plan.ts` + `apply-contract-audit.ts`: riconciliazione del 07/10/2026 su contratti e partner con nomi codificati e regole SOS.
- `correct-sos-lead-amounts.ts`, `repair-sos-installments.ts`, `rewrite-sos-paid.ts`: correzioni SOS Utenze su ordini e ID codificati.
- `audit-installments.ts` → `plan-installment-corrections.ts` → `apply-installment-corrections.ts` → `verify-installment-corrections.ts`: pipeline del 13/10/2026 per le rate.
- `inspect-woo-migration.ts`, `stage-woo-migration.ts`, `finalize-woo-migration.ts`: passaggio dal motore sconti CCM al portale (attese 36 coupon e 14 abbonamenti; casi speciali MROSSI10 e AICEL10).

**Packaging Node/SiteGround, sostituito dalla pipeline .NET**
- `package-production.mjs`, `package-runtime.mjs`.
- `package-partner-campaigns.mjs`: zip del plugin PHP. Serve ancora sotto altra forma, se il plugin resta.

---

## 8. Fragilità, duplicazioni e debito tecnico da non portare

**Possibili bug funzionali**
- **Il rimborso parziale Stripe può essere annullato da una sync successiva.** `processStripeRefund` imposta lo stato `partially_refunded` e riduce la commissione, che resta pending. La successiva `syncAllSales`, che su Stripe rilegge sempre da `SYNC_SINCE` (L810), fa l'upsert della sessione con `payment_status` "paid" e ricalcola l'importo pieno.
- **La sync WooCommerce prende solo ordini con un affiliate code nelle `coupon_lines`** (L850-852). I rinnovi con attribuzione ereditata o manuale arrivano solo via webhook. Inoltre il cursore avanza anche se ci sono errori (L860-868) e si riparte da cursore − 7 giorni.
- **Uno stato WooCommerce non pagabile come on-hold o pending annulla anche le commissioni `payable`** (L498-499).
- **Gli ID personali divergono:** il partner che cambia email (`auth/profile`) non aggiorna `collaborators.email`, e il successivo salvataggio admin del collaboratore la sovrascrive (`admin/collaborators` L96-101). Anche il login di accesso usa l'email del collaboratore.
- **`netTotal` WooCommerce = `order.total`**, con IVA e spedizione incluse, ed è la base della regola "percentage". Le regole "product" usano invece `line.total`, IVA esclusa: incoerenza.
- `recalculateNetworkCommissionsForCollaborator` (L565-570) non filtra `isManual=false`, a differenza di `FromSource` (L594-600).
- **Comportamenti diversi fra WooCommerce e Stripe:** `first_payment` su WooCommerce vale "12 mesi di rate", su Stripe `duration:"once"`. Lo sconto rinnovo Stripe dal 13° mese non è implementato.
- **Webhook WooCommerce fragili:** senza delivery-id l'idempotenza si perde; `coupon.deleted` e `order.deleted` hanno un payload minimo non gestito esplicitamente.

**Architettura e sicurezza**
- **Effetti collaterali in GET:** `GET /api/portal/data` esegue rinnovi tacito e ricalcoli a ogni caricamento, per qualunque utente. Va spostato in un job schedulato.
- **Stato in memoria per processo:** rate limit di login e recupero, `activeSyncScope`, `busy` delle attribuzioni, cache del catalogo, coda WooCommerce, contatore `queued`. Non funziona con più istanze. In .NET servono cache e lock distribuiti (DB o Redis) e `IHostedService` per i job.
- **Dataset admin troncati:** `portal/data` carica tutto in un colpo con limiti di 500 (vendite, commissioni, lead) senza paginazione, e la UI calcola KPI e filtri lato client. Commissioni e vendite oltre la 500ª sono invisibili e non lavorabili.
- **`portalPermissions` applicati quasi solo in UI** (punto 4). `users.permissions` dei partner è un dato morto e disallineato.
- **CSRF:** `proxy.ts` accetta richieste senza Origin e senza Referer. Meglio usare l'antiforgery token di ASP.NET.
- **Codici Revolut in chiaro:** `rawCode` è salvato in chiaro, il che vanifica il digest.
- **Secondo me il base64 in PostgreSQL** per i file fino a 25 MB (`private_files`) andrebbe sostituito con blob storage o filesystem, più una tabella di metadati.

**Logiche codificate e duplicazioni**
- **Valori fissi nel codice:** filtro partner `ILIKE '%revolut%'` (crediti, UI); ID prodotti di default 43109/43110/43111/43112, 6641/34129/35143; apertura 43112 nascosta nel form; modello `"gpt-6-astra"`; beneficiario mensile unico in una variabile d'ambiente.
- **Il riconoscimento del codice "segnalazione" ha 5 varianti diverse:**
  - `startsWith SEGNALAZIONE|SEGNALAZIONI` (`affiliate-coupons`);
  - `/^SEGNALAZION(?:E|I).*10$/` (`leads`, `couponKind`);
  - `/^SEGNALAZION(?:E|I)/` (`ServicesView`);
  - `/^segnalazioni/i` (`subscription-attribution` L24);
  - `startsWith("SEGNALAZION")` (`CouponEditor`).
  - Da unificare in una sola funzione.
- **Duplicazioni:**
  - `isStrongPassword` copiata 4 volte (`auth/password`, `auth/profile`, `admin/partner-users`, `admin/users`), senza il limite di 72 byte presente solo in `recoveryPasswordValid` (bcrypt tronca a 72 byte);
  - match della regola prodotto e formula ripetuti tra rete e diretta;
  - calcolo dell'anniversario in `commission-period` e `woo-coupon-policy`, più nel PHP;
  - visita dei discendenti in 5 punti;
  - `canAdmin` lato client.
- **Codice morto:**
  - `preservedStatus` (sales L430-432);
  - `app/chatgpt-auth.ts` e `hooks/use-mobile.ts`, mai importati;
  - `AdminEditor` generico ("salvataggio non ancora collegato");
  - sezione Vendite senza voce di menu;
  - permesso `sales` non assegnabile;
  - pulsanti Bell e "Filtri";
  - `revolutActivationUrl`, usata solo nei test;
  - rimozione delle piattaforme coupon non raggiungibile dalla UI.
- **Monolite UI:** `app/page.tsx` è di 2767 righe in un singolo client component, con logica di business ripetuta (calcolo dei prezzi scontati, anteprima payout). In MVC conviene un view model per sezione e servizi di dominio condivisi.

**Scelte da confermare con il business prima di replicarle**
- Il ricalcolo storico del coupon riporta le commissioni approvate (`payable`) a pending.
- Disattivare una regola payout annulla le pending collegate.
- Cancellare un contratto è un hard delete.
- Le regole di rete supportano solo il tipo "product".
- I contratti in stato `expired` continuano a valere per le vendite dentro il loro periodo.
- `create-partner-access-batch.ts` usa password prevedibili: va forzato il cambio al primo accesso per gli account creati così.
