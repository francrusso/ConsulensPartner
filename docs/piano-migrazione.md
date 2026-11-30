# Piano di migrazione: dal portale affiliazioni a ConsulensPartner

Data: 27/11/2026. Stato: **approvato nelle scelte principali** (paragrafo 10); restano da decidere il questionario
Revolut e il server di produzione.

Questo documento descrive come portare il portale affiliazioni (`collaborazioni-consulens/portale-affiliazioni-consulens`,
Next.js + PostgreSQL + due plugin PHP per WooCommerce) in una nuova applicazione **ConsulensPartner**, costruita come
ConsulensHr e con la grafica di ConsulensNew (nella variante grigia), senza perdere funzionalità né dati.

Fonti: il grafo graphify del portale (1858 nodi, 100 comunità, 26/11/2026), la lettura di codice, documenti e plugin,
e la documentazione di ConsulensHr (`docs/architettura.md`, `docs/sviluppo.md`) e di ConsulensNew (`docs/UI-styles.md`,
`docs/wordpress/LICENZE-PLUGIN.md`). Gli inventari completi, con file e righe, sono in
[inventario-portale.md](inventario-portale.md) e [inventario-plugin-php.md](inventario-plugin-php.md).

## 1. Perché, e cosa cambia davvero per la sicurezza

Com'è oggi:

| Pezzo | Tecnologia | Dove gira |
|---|---|---|
| Portale (partner e back office) | Next.js 16 / Node 22, 566 pacchetti npm (95 in produzione) | SiteGround, progetto Node.js su `collaborazioni.consulens.online` |
| Database del portale | PostgreSQL | SiteGround, **senza TLS** (rifiutato dal server, verificato il 01/10/2026) |
| Connettore WooCommerce 0.4.6 | PHP, plugin WordPress | sito `consulens.online`, stesso account SiteGround |
| Campagne partner 0.6.16 (Revolut) | PHP, plugin WordPress | come sopra |
| Vecchio CCM (`consulens-collab-manager`) | PHP, plugin WordPress con un proprio motore commissioni | come sopra, ancora attivo |

Tre precisazioni prima di decidere:

1. **Il portale non è in PHP.** Il PHP sta solo dentro WordPress. Riscrivere il portale in .NET elimina Node, npm e
   l'hosting condiviso dal portale; il PHP si riduce (paragrafo 6) ma una parte resta finché il negozio è WooCommerce,
   perché sconti, prenotazione dei codici e rinnovi degli abbonamenti si agganciano al checkout di WooCommerce.
2. **Linux non è il problema in sé.** ConsulensHr gira in un container Linux su Render. I rischi veri di oggi sono:
   hosting condiviso con il negozio (stessa quota e stesso account), aggiornamenti del sistema non sotto il nostro
   controllo, database senza cifratura, plugin PHP con rotte e AJAX pubblici, un terzo plugin legacy ancora attivo.
3. **Cosa guadagniamo con .NET in stile ConsulensHr**: ASP.NET Identity (blocco dopo i tentativi falliti, token di
   invito e recupero firmati, chiavi in database), antiforgery su ogni form, query parametrizzate di EF Core, pacchetti
   ufficiali Microsoft e Stripe.net con versioni centralizzate, build con `TreatWarningsAsErrors`, server IIS e SQL
   Server gestiti da voi come per ConsulensNew, connessione al database cifrata, nessun hosting condiviso con il negozio.

## 2. Destinazione: com'è fatto ConsulensPartner

Stesso schema di ConsulensHr, con prefisso `CP` (ConsulensHr usa `CL`):

```
ConsulensPartner.sln
Directory.Build.props        .NET 10, Nullable, TreatWarningsAsErrors
Directory.Packages.props     versioni dei pacchetti centralizzate
dotnet-tools.json            dotnet-ef fissato
src/
  CP.Domain/                 entità e regole: collaboratori, contratti, regole economiche, coupon, vendite,
                             commissioni, campagne e codici, lead, materiali. Nessuna libreria esterna.
  CP.Infrastructure/         EF Core (SQL Server in produzione, schema "partner"; SQLite in locale e nei test),
                             Identity, email, archivio file, client WooCommerce / Stripe / ActiveCampaign / OpenAI,
                             coda webhook, importazione CSV
  CP.Web/                    controller MVC, viste Razor, endpoint dei webhook, servizi in background
tests/
  CP.Tests/                  dominio, persistenza, app web completa (WebApplicationFactory)
wordpress/
  consulens-partner-adapter/ il plugin WooCommerce ridotto (paragrafo 6), con i suoi test PHP
strumenti/
  esporta-portale/           script SQL che esportano in CSV i dati del vecchio portale (paragrafo 7)
docs/
```

### Database: SQL Server, e SQLite in locale

La produzione sarà su IIS con SQL Server, come ConsulensNew, ma più avanti: **per ora si lavora solo in locale**.
In locale e nei test si usa SQLite (nessun server da installare, come la demo di ConsulensHr); chi vuole provare il
provider vero può avviare SQL Server in un container Docker. Il codice non usa funzioni di un solo database. Le
funzioni PostgreSQL usate oggi si sostituiscono così:

| Oggi (PostgreSQL) | In ConsulensPartner |
|---|---|
| `jsonb` (snapshot, payload, configurazioni) | testo JSON (`nvarchar(max)` su SQL Server); le configurazioni che servono al calcolo diventano colonne e tabelle |
| advisory lock (`pg_advisory_xact_lock`, `hashtext`) per "una sola operazione in attesa per campagna" | indice univoco filtrato `(CampagnaId) WHERE Stato = 'InAttesa'` (SQL Server e SQLite lo supportano entrambi) |
| `SELECT … FOR UPDATE` (pagamenti mensili, ricalcolo storico) | `UPDATE` condizionale sullo stato (`ExecuteUpdate … WHERE Stato = 'Pagabile'`) dentro una transazione |
| `ILIKE` | collation senza distinzione di maiuscole (SQL Server) e `NOCASE` (SQLite) |
| `uuid`, `numeric(12,2)`, `numeric(7,4)` | `uniqueidentifier`, `decimal(12,2)`, `decimal(7,4)` |
| `timestamptz` | date e ore in UTC (`datetime2` su SQL Server): SQLite non sa confrontare né ordinare i `DateTimeOffset` nelle query |
| file in base64 nella tabella `private_files` | archivio su disco fuori da `wwwroot`, come `ArchivioSuDisco` di ConsulensHr (sul server IIS il disco è persistente) |

Regole riprese da ConsulensHr: codice, nomi, commenti e messaggi in italiano; regole di business nel dominio con
`DomainException`; controller che usano `Prova(...)`; cookie di autenticazione con scadenza mobile; chiavi di Data
Protection nel database; documenti solo nell'archivio (mai in `wwwroot`); segreti solo in user-secrets o variabili
d'ambiente. Grafica: i file di `wwwroot/assets` copiati **invariati** da ConsulensNew; la palette in un solo file
caricato per ultimo, `assets/css/tema-grigio.css` (come `tema-beige.css` di ConsulensHr: cornice grigio chiaro,
contenuto bianco, stati colorati, pulsanti blu scuro, logo Consulens originale); gli stili propri in
`wwwroot/css/site.css`; pagine con lo schema di ConsulensHr (intestazione della scheda, sezioni con titolo, campi in
griglia, stati con pallino), descritto in [sviluppo.md](sviluppo.md).

### Ruoli e permessi

| Oggi | In ConsulensPartner | Note |
|---|---|---|
| `super_admin` | ruolo `Amministratore` | unico a gestire gli utenti dello staff e l'anteprima del portale di un partner |
| `admin`, `accounting`, `support` + permessi | ruolo `Staff` + claim di permesso | permessi di oggi: `collaborators`, `leads`, `coupons`, `sales`, `commissions`, `materials`, `contracts`, `integrations` (`admin_users` resta del solo amministratore). Diventano politiche `[Authorize(Policy = ...)]` |
| `partner` | ruolo `Partner` | vede solo il proprio collaboratore e la propria rete |
| `portalPermissions` del collaboratore | claim o tabella | sezioni del portale partner: `dashboard`, `leads`, `commissions`, `services`, `materials`, `contracts`, `network` |

Il perimetro del partner si applica come in ConsulensHr: un middleware mette in `PerimetroCollaboratori` il
collaboratore dell'utente e i suoi affiliati, e i filtri globali di `AppDbContext` nascondono il resto in ogni query.

## 3. Mappa della piattaforma attuale (dal grafo)

Le comunità principali del grafo e i loro legami:

```mermaid
flowchart LR
    subgraph WP["WordPress / WooCommerce (PHP)"]
        CK["Checkout e coupon<br/>connector + campagne"]
        SUB["Abbonamenti e rinnovi<br/>WooCommerce Subscriptions"]
        CODES["Tabelle codici e crediti<br/>MySQL"]
    end
    subgraph Portale["Portale Next.js"]
        WH["Webhook firmati<br/>WooCommerce e Stripe"]
        ENG["Motore vendite e commissioni<br/>lib/integrations/sales.ts"]
        ADM["API amministrative<br/>collaboratori, coupon, contratti, regole"]
        CAMP["Campagne partner Revolut<br/>lotti, consegne, crediti"]
        AUTH["Login e sessioni"]
        UI["app/page.tsx<br/>portale partner + back office"]
    end
    STRIPE["Stripe"]
    AC["ActiveCampaign"]
    OAI["OpenAI<br/>analisi contratti"]

    CK -- "webhook order/coupon" --> WH
    STRIPE -- "webhook" --> WH
    WH --> ENG
    ADM -- "REST wc/v3 coupons, subscriptions" --> CK
    ADM --> ENG
    CAMP -- "REST wc/v3/consulens-campaigns" --> CODES
    ADM -- "promotion code" --> STRIPE
    UI --> ADM
    UI --> AUTH
    ADM -- "lead" --> AC
    ADM -- "PDF" --> OAI
```

Nodi più collegati: `getDb()` (108 legami), `requireAdminPermission()` (47), `AdminSection()` (39),
`PartnerCampaignManager()` (33), `auditLogs` (29). Tutta l'interfaccia sta in un solo file, `app/page.tsx` (2767 righe).

Flusso centrale, ricostruito dai legami del grafo:

1. `POST /api/webhooks/woocommerce` → `validSignature()` → `storeWebhookEvent()` → `processWooOrder()` o `syncWooCoupon()`.
2. `processWooOrder()` → codici di attribuzione (`wooAttributionCodes()`, attribuzione manuale) → `couponByCode()` → `upsertSale()`.
3. `upsertSale()` → `preserveKnownPeriods()` → `reconcileRefundedCommission()` → `calculateCommission()`.
4. `calculateCommission()` → `couponBeneficiaries()` → `calculateCommissionForBeneficiary()` (periodo e fase iniziale/rinnovo)
   e `calculateNetworkCommissions()` (retrocessioni ai superiori in gerarchia).
5. Stripe fa lo stesso con `processStripeCheckoutSession()`, `processStripeInvoice()` (rinnovi) e `processStripeRefund()`.
6. Ogni modifica di contratto, regola economica o gerarchia richiama `recalculateCollaboratorCommissions()` e
   `recalculateNetworkCommissionsForCollaborator()`.

## 4. Inventario funzionale e destinazione

### Portale partner

| Sezione oggi (`app/page.tsx`) | Cosa fa | In ConsulensPartner |
|---|---|---|
| Cruscotto (`DashboardView`) | codici sconto, tracking link, KPI, commissioni con filtri e fasi | `HomeController` (Panoramica) |
| Rete (`NetworkView`) | affiliati subordinati e loro risultati | `ReteController` |
| Lead (`LeadView`) | segnalazione di un cliente, storico e stato; invio ad ActiveCampaign | `LeadController` |
| Servizi (`ServicesView`) | listino WooCommerce con prezzo scontato dal coupon, link cliente | `ServiziController` |
| Materiali (`MaterialsView`) | libreria con ricerca, categorie e download autorizzato | `MaterialiController` |
| Contratto (`ContractView`) | stato firma, scadenze, rinnovi, condizioni economiche, PDF firmato | `ContrattoController` |
| Profilo | cambio email di accesso e password | `AccountController` |

### Back office

| Sezione oggi | Cosa fa | In ConsulensPartner |
|---|---|---|
| Panoramica (`AdminDashboard`) | indicatori, contratti, commissioni recenti | `HomeController` |
| Collaboratori (`CollaboratorEditor`) | anagrafica, tipo (partner/affiliato/influencer), gerarchia senza cicli, permessi del portale, accesso partner, anteprima | `CollaboratoriController` |
| Coupon | coupon WooCommerce e Stripe, beneficiari, vincoli per prodotto, regole sui rinnovi, scrittura della policy nei meta WooCommerce | `CouponController` |
| Vendite | registro delle vendite attribuite | `VenditeController` |
| Commissioni (`CommissionEditor`, `CommissionPaymentDialog`) | modifica, inserimento manuale, approvazione, pagamento, azioni di massa, ricalcolo storico | `CommissioniController` |
| Regole economiche (`PayoutRulesManager`) | regole per prodotto e variante, predefinita unica, disattivazione senza perdere lo storico | `RegoleEconomicheController` |
| Contratti (`ContractEditor`) | stati, date, ricorrenza e rinnovo tacito, PDF firmato, analisi assistita del PDF con OpenAI | `ContrattiController` |
| Lead (`LeadEditor`) | stato commerciale, note, esito ActiveCampaign | `LeadController` (area staff) |
| Materiali (`MaterialEditor`) | file o link, visibilità per pubblico o per collaboratore | `MaterialiController` (area staff) |
| Campagne partner | campagne Revolut, lotti di codici, consegne per piano, export CSV; crediti e report crediti partner non si portano (decisione 7) | `CampagneController` |
| Attribuzioni abbonamenti (`SubscriptionAttributionDialog`) | collegamento manuale abbonamento → primo ordine → coupon | `AttribuzioniController` |
| Integrazioni (`IntegrationDetails`) | stato delle connessioni, sincronizzazioni manuali, ultimi webhook | `IntegrazioniController` |
| Utenti staff (`AdminUserEditor`) | ruoli, permessi, sospensione con revoca delle sessioni | `UtentiController` |
| Registro attività | audit log di ogni modifica | `RegistroController` |

### Servizi senza interfaccia

| Oggi | Problema | In ConsulensPartner |
|---|---|---|
| `POST /api/jobs/monthly-payments`, chiamato da uno scheduler esterno con `CRON_SECRET` | dipende da un cron fuori dall'app | servizio in background `PagamentiMensili`, orario Europe/Rome, come `ControlloScadenze` di ConsulensHr |
| Rinnovo tacito dei contratti e ricalcolo delle commissioni dentro `GET /api/portal/data` | ogni apertura del portale scrive nel database | servizio in background giornaliero + ricalcolo solo quando cambia un contratto o una regola |
| Webhook elaborati nella richiesta; risposta 500 se l'elaborazione fallisce | WooCommerce può sospendere il webhook dopo errori ripetuti (lo segnala il README del connettore); senza `X-WC-Webhook-Delivery-ID` l'idempotenza si perde | risposta 200 appena l'evento è salvato; elaborazione da una coda in background con tentativi; idempotenza sulla chiave dell'ordine |
| Stato tenuto in memoria del processo: limiti di login e recupero, coda WooCommerce, cache del catalogo, flag `busy` | si azzera a ogni riavvio e non regge più istanze | blocco di Identity e lock nel database, cache con scadenza |
| Protezione CSRF in `proxy.ts` | lascia passare le richieste senza `Origin` e senza `Referer` | token antiforgery di ASP.NET su ogni form |
| `rawCode` dei codici campagna salvato in chiaro | rende inutile il digest | cifrato con Data Protection, leggibile solo per l'export |

## 5. Regole da conservare esattamente

Il dettaglio completo, con file e righe, è in [inventario-portale.md](inventario-portale.md), paragrafo 5. Qui le regole
che decidono quanto si paga, in breve.

**Vendita e attribuzione**

- Un ordine WooCommerce entra nel registro solo se ha un coupon affiliato con proprietario, oppure un'attribuzione
  manuale. Coupon di proprietari diversi nello stesso ordine sono un errore.
- `netTotal` = totale dell'ordine (IVA e spedizione comprese); `grossTotal` = totale + sconti. Una vendita è ricorrente
  se ha il meta `_subscription_renewal` o un'attribuzione con primo ordine diverso.
- Data di competenza: data di pagamento, poi data di creazione, poi data di inserimento.
- Stripe: sessioni di checkout (prima vendita) e fatture `subscription_cycle` (rinnovi, con il coupon della vendita
  d'origine se manca); `charge.refunded` per i rimborsi.

**Calcolo**

- Pagabili: WooCommerce `processing`/`completed`, Stripe `paid`/`complete`/`succeeded`. Rimborsato, annullato, fallito o
  cestinato: rettifica completa; altri stati: le commissioni automatiche pending e payable diventano annullate.
- Beneficiari: proprietario del coupon (diretta) più gli assegnati secondo `payoutMode` (`all` o solo chi riceve), e la
  catena dei superiori del proprietario (rete). Con attribuzione manuale: principale + collaboratori di rete indicati,
  senza gerarchia.
- Origine del cliente: lead se il codice è di segnalazione, altrimenti quella salvata sul coupon o sull'attribuzione.
- Contratto valido: `signed_active` **o `expired`**, con la data di competenza nel periodo; vince il più recente.
- Tipi di regola: `fixed` (importo per vendita), `percentage` (sul netto), `product` (riga per riga, solo WooCommerce).
  Per `product` la regola si cerca nell'ordine: variante di fatturazione automatica, variante esatta, prodotto.
  Formula di riga: percentuale = totale riga × valore / 100; fisso = valore × mesi di fatturazione / 12 × quantità.
- Fase iniziale o rinnovo dall'anniversario della sottoscrizione (29/02 → 28/02): le rate mensili e trimestrali del
  primo anno sono iniziali. Le righe di rinnovo si saltano se la regola non vale per i rinnovi.
- Rete: solo regole `product`, con gli importi `network*`.
- Commissioni manuali, payable o pagate non si ricalcolano mai.

**Rimborsi**

- Commissione già pagata: nuova commissione negativa proporzionale, manuale, senza vendita, idempotente per riferimento.
- Non pagata: annullata se il rimborso è totale, ridotta e "da riesaminare" se parziale.

**Ciclo di vita e pagamenti**

- pending → payable → paid, oppure cancelled. Una pagata non si cancella: si registra una rettifica.
- Pagamenti mensili: dal giorno 10 (ora italiana) sono pagabili le competenze dei mesi precedenti; oggi riguarda **un
  solo beneficiario**, fissato in `MONTHLY_PAID_COLLABORATOR_ID`, e segna "pagato" senza trasferire denaro.

**Ricalcoli**

Si ricalcola quando cambiano coupon, contratto, regola economica, superiore in gerarchia, al rinnovo tacito e alla
sincronizzazione dei collaboratori. Il ricalcolo storico di un coupon riporta a pending anche le payable.

**Altre regole con effetti economici**

Rinnovo tacito dei contratti (mesi aggiunti fino a superare oggi, niente sovrapposizioni), policy dei coupon scritta nei
meta WooCommerce e i coupon Stripe equivalenti, codici delle campagne (digest SHA-256, lotti fino a 500, coda delle
operazioni con revisione), consegne per piano Revolut, attribuzione manuale degli abbonamenti in due fasi con revisione.

### Anomalie trovate

Il porting riproduce la logica com'è. Questi punti però sembrano errori o scelte da confermare: per ognuno, prima di
scrivere il codice, si prepara un esempio numerico con il comportamento di oggi e quello proposto, e si sceglie.

| # | Cosa succede oggi | Dove |
|---|---|---|
| A1 | Un rimborso parziale Stripe riduce la commissione, ma la sincronizzazione successiva rilegge la sessione come "pagata" e ricalcola l'importo pieno | `sales.ts` L745-773 e L810 |
| A2 | Un ordine WooCommerce che passa a `on-hold` o `pending` annulla anche le commissioni già approvate (`payable`) | `sales.ts` L497-500 |
| A3 | La regola `percentage` usa il totale dell'ordine con IVA e spedizione; la regola `product` usa il totale della riga senza IVA | `sales.ts` L349-396 |
| A4 | Il ricalcolo della rete per un collaboratore annulla anche le commissioni manuali pending (manca il filtro) | `sales.ts` L565-570 |
| A5 | `first_payment` vale 12 mesi di rate su WooCommerce e un solo pagamento su Stripe; lo sconto dei rinnovi dal 13° mese non c'è su Stripe | `coupons/route.ts`, `stripe.ts` |
| A6 | La sincronizzazione WooCommerce prende solo gli ordini con un codice nelle righe coupon: i rinnovi con attribuzione ereditata arrivano solo dai webhook | `sales.ts` L850-868 |
| A7 | Il codice "segnalazione" si riconosce in 5 modi diversi | `affiliate-coupons.ts`, `leads`, `subscription-attribution.ts`, UI |
| A8 | Il partner che cambia email non aggiorna il collaboratore, e il salvataggio successivo dello staff la sovrascrive | `auth/profile`, `admin/collaborators` L96-101 |
| A9 | I permessi del portale partner (`portalPermissions`) sono applicati quasi solo nell'interfaccia: `portal/data`, materiali e contratto restituiscono i dati anche senza permesso | `portal/data`, download |
| A10 | Le liste dello staff caricano al massimo 500 vendite, commissioni e lead, senza paginazione: oltre la 500ª non si vedono | `portal/data` |
| B1 | Disattivare una regola economica annulla le pending collegate; cancellare un contratto è definitivo; i contratti `expired` valgono ancora per le vendite del loro periodo; la rete supporta solo regole `product` | scelte di business |
| B2 | Gli account partner creati in blocco hanno password prevedibili (`PartCons{Nome}26!`): all'importazione va forzato il cambio | `scripts/create-partner-access-batch.ts` |

### Decisioni sulle anomalie (27/11/2026)

Tutte decise il 27/11/2026, ognuna dopo un esempio numerico:

| # | Decisione |
|---|---|
| A1 | si corregge: il rimborso è un dato della vendita che la sincronizzazione non può cancellare |
| A2 | si corregge: la commissione si sospende (opzione A) |
| A3 | si corregge: percentuale sul totale di riga senza IVA e spedizione, anche su Stripe e anche per le commissioni in attesa delle vendite passate |
| A4 | si corregge: le commissioni di rete corrette a mano non si toccano più nei ricalcoli |
| A5 | resta com'è: Stripe applica gli sconti in modo diverso da WooCommerce, e la scheda del coupon lo dice chiaramente |
| A6 | si corregge: la sincronizzazione riconosce anche i rinnovi con attribuzione ereditata e riprova gli ordini andati in errore |
| A7 | si corregge: il tipo segnalazione/cliente diventa un campo del coupon |
| A8 | si corregge: una sola email per scheda e accesso, con conferma del nuovo indirizzo |
| A9, A10 | si correggono: permessi controllati sul server, liste con paginazione |
| B1 | restano come oggi: disattivare una regola annulla le commissioni in attesa collegate; l'eliminazione di un contratto è definitiva; i contratti scaduti valgono per le vendite del loro periodo; la rete solo con regole per prodotto |
| B2 | non approvata: all'importazione non si forza il cambio delle password create in blocco |

Nel confronto del paragrafo 9 le differenze dovute alle correzioni si separano da quelle da spiegare.

**A1. Rimborsi Stripe annullati dalla sincronizzazione: si corregge.** Il rimborso diventa un dato della vendita
(importo rimborsato cumulato, da `charge.amount_refunded`) che cambiano solo gli eventi di rimborso: sincronizzazione e
webhook di pagamento aggiornano il resto della vendita ma non lo toccano, e il calcolo parte sempre dalla base meno la
quota rimborsata. Verificando il codice è emerso che oggi la sincronizzazione annulla anche i rimborsi **totali**: la
sessione Stripe resta "paid", quindi la commissione annullata torna in attesa con l'importo pieno.

Vendita Stripe con base 100 €, regola 10 %:

| Momento | Oggi | Dopo la correzione |
|---|---|---|
| Pagamento | 10,00 € in attesa | 10,00 € in attesa |
| Rimborso di 30 € | 7,00 € da riesaminare | 7,00 € da riesaminare |
| Sincronizzazione successiva | **10,00 € in attesa** | 7,00 € da riesaminare |
| Rimborso totale | annullata | annullata |
| Sincronizzazione successiva | **10,00 € in attesa** | annullata |
| Commissione già pagata, poi rimborso di 30 € | rettifica di −3,00 € | uguale |

**A2. Ordine che torna in attesa o in sospeso: si corregge.** Ordine WooCommerce in lavorazione, commissione di 10 €
già approvata:

| Momento | Oggi | Opzione A: sospesa | Opzione B: da riapprovare |
|---|---|---|---|
| L'ordine passa in sospeso (`on-hold`) | annullata, il partner non la vede più | sospesa: resta approvata ma è esclusa da ogni pagamento, anche mensile | torna in attesa, 10,00 € |
| L'ordine torna in lavorazione | 10,00 € in attesa: l'approvazione è persa | di nuovo pagabile, senza riapprovare | resta in attesa: va riapprovata |
| L'ordine viene annullato | annullata | annullata | annullata |

Scelta: **opzione A**. Lo stesso vale per le commissioni non ancora approvate: sospese invece che annullate, e di
nuovo in attesa quando l'ordine torna pagabile. Il partner non vede le commissioni sospese, come oggi non vede quelle
in attesa.

**A3. Base delle regole a percentuale: si corregge, entrambe sul totale di riga.** WooCommerce: somma dei
`line_items[].total` (dopo lo sconto, senza IVA, spedizione e commissioni). Stripe, che oggi usa il totale pagato:
totale dopo lo sconto senza IVA e senza spedizione (`amount_total − total_details.amount_tax −
total_details.amount_shipping` per le sessioni, `total_excluding_tax` per le fatture di rinnovo). Esempio Stripe:
abbonamento da 100 € con sconto del 10 %, pagati 109,80 € IVA compresa; con il 10 % oggi 10,98 €, dopo 9,00 €.

Ordine WooCommerce: prodotto da 100 € con coupon del 10 % (riga 90,00 €), IVA 22 % 19,80 €, spedizione 5,00 € + IVA
1,10 €; totale ordine 115,90 €.

| Regola del contratto | Oggi | Dopo la correzione |
|---|---|---|
| Percentuale 10 % | 11,59 € | 9,00 € |
| Per prodotto 10 % | 9,00 € | 9,00 € |
| Fissa 15 € | 15,00 € | 15,00 € |

Vale anche per il passato: dopo l'importazione si ricalcolano con la nuova base **tutte le commissioni automatiche in
attesa**, anche di vendite vecchie; approvate, pagate e manuali non cambiano. Il ricalcolo si fa una volta, in modo
controllato: prima un rapporto con importo vecchio e nuovo di ogni commissione, poi l'applicazione su conferma
(paragrafo 9).

**A4. Commissioni di rete corrette a mano: si corregge.** Luca riceve una retrocessione di rete di 20 € e lo staff
la porta a 25 € (diventa manuale). Quando si salva il contratto di Luca, oggi la commissione da 25 € viene annullata e
nessun ricalcolo la ripristina, perché è manuale. Dopo: il ricalcolo della rete esclude le manuali, come già fa
`recalculateNetworkCommissionsFromSource`, e i 25 € restano.

**A5. Sconti dei coupon su Stripe: resta com'è.** Abbonamento mensile da 50 €, coupon 20 % il primo anno e 10 % dal
13° mese:

| Mese | WooCommerce | Stripe |
|---|---|---|
| "Solo primo anno", mese 1 | 40 € | 40 € |
| "Solo primo anno", mesi 2-12 | 40 € | 50 € (Stripe sconta solo il primo pagamento) |
| "Anche dopo", mesi 1-12 | 40 € | 40 € |
| "Anche dopo", dal 13° mese | 45 € | 50 € (lo sconto dei rinnovi non si applica) |

La scheda del coupon mostra questo comportamento accanto a ogni opzione, quando il coupon vale anche su Stripe.

**A6. Sincronizzazione WooCommerce: si corregge.** Tre rinnovi mensili di un abbonamento nato con MROSSI10 (5 € di
commissione ciascuno) arrivano mentre il portale è irraggiungibile. Oggi la sincronizzazione prende solo gli ordini
con un codice affiliato nelle righe coupon, quindi non li vede: i 15 € non nascono mai. Dopo: la sincronizzazione
riconosce anche gli ordini con `consulens_subscription_attributions` (il connettore li aggiunge già alle risposte
REST), e gli ordini andati in errore restano in un elenco da riprovare invece di finire dietro il cursore (oggi si
riparte da cursore − 7 giorni e il resto si perde).

**A7. Codici di segnalazione: si corregge.** Il tipo segnalazione/cliente è un campo della scheda coupon e vale per
commissioni, lead, attribuzioni e tipo del coupon. All'importazione diventano "segnalazione" i coupon il cui codice
inizia con SEGNALAZIONE o SEGNALAZIONI (la regola che oggi decide le commissioni); da lì in poi conta solo il campo.
Per i lead inviati dal partner si usa il suo coupon di segnalazione attivo; se ne ha più di uno, quello indicato come
predefinito (all'importazione: quello che finisce con 10, come oggi).

**A8. Email del partner: si corregge.** Mario cambia l'email di accesso da mario@vecchia.it a mario@nuova.it; poi lo
staff salva la sua scheda per cambiare un permesso: oggi l'accesso torna a mario@vecchia.it e Mario non entra più.
Dopo: una sola email per scheda e accesso. Il cambio dal profilo vale dopo la conferma con un link inviato al nuovo
indirizzo (`GenerateChangeEmailTokenAsync` di Identity); se la cambia lo staff, si aggiornano insieme scheda e accesso.

**A9 e A10. Permessi e liste: si correggono.** Ogni permesso del portale partner si controlla anche sul server (dati,
download dei materiali, PDF del contratto, rete); le liste dello staff hanno paginazione e filtri calcolati sul server.

**B1. Scelte di business: restano come oggi.**

- Disattivare una regola economica annulla le commissioni in attesa dei contratti che la usano, anche per vendite di
  quando la regola valeva (regola disattivata il 15/12: la commissione di 30 € del 20/11 non approvata si annulla).
  L'interfaccia lo avvisa prima della conferma, con il numero e il totale delle commissioni che si annulleranno.
- L'eliminazione di un contratto è definitiva e annulla le commissioni in attesa del suo periodo. Anche qui un avviso
  con numero e totale prima della conferma.
- Un contratto scaduto vale ancora per le vendite fatte nel suo periodo.
- La retrocessione di rete esiste solo nelle regole per prodotto; le schede della regola e del contratto lo dicono.

**B2. Password create in blocco: non approvata.** All'importazione non si forza il cambio delle password create con
`scripts/create-partner-access-batch.ts`.

## 6. WordPress: cosa resta in PHP

> **Superato il 30/11/2026**: non resta PHP scritto da noi. Le tabelle qui sotto restano come inventario di quello che i plugin fanno oggi; dove va ognuna di queste funzioni senza PHP è in `docs/senza-php.md`.

Lo schema da seguire è quello già usato da ConsulensNew per il plugin delle licenze: **il plugin fa da interfaccia,
la decisione sta nell'API .NET**. Qui però una parte deve restare nel PHP, perché agisce dentro il checkout.

### Deve restare dentro WooCommerce

| Funzione | Dove oggi | Perché |
|---|---|---|
| Validazione dei coupon del portale e sconto per prodotto o variante | `woocommerce-connector/checkout.php:36-103` | filtri `woocommerce_coupon_is_valid` e `woocommerce_coupon_get_discount_amount` |
| Valutatore della policy (fase iniziale o rinnovo dall'anniversario) | `woocommerce-connector/policy.php:26-95` | il checkout non deve dipendere dalla disponibilità del portale; si replica anche in .NET per le anteprime |
| Cattura della policy sul nuovo abbonamento e ricalcolo del rinnovo prima dell'addebito | `woocommerce-connector/subscriptions.php:81-143` | hook di WooCommerce Subscriptions |
| Data di competenza del rinnovo (`_consulens_period_at`) | `woocommerce-connector/commission-period.php:57-66` | si perde quando WooCommerce Subscriptions fa avanzare la data |
| Filtro dei webhook (solo ordini e coupon affiliati) | `woocommerce-connector/webhooks.php:25-51` | evita di mandare al portale i dati di tutti i clienti |
| Coupon virtuale dei codici campagna, controlli del carrello, prenotazione atomica del codice | `woocommerce-partner-campaigns/checkout.php:26-181` | hook di coupon, carrello e checkout; la prenotazione è un `UPDATE` condizionale nello stesso database dell'ordine |
| Tabella locale dei codici (copia) | `woocommerce-partner-campaigns/storage.php` | il checkout la legge in modo sincrono |
| Pagamento e rimborso → stato del codice e avvio della prova | `woocommerce-partner-campaigns/checkout.php:183-222`, `activation.php` | hook di pagamento |
| Link cliente `?revolut_code=` e ordini manuali dall'admin | `customer-links.php`, `manual-orders.php` | sessione, carrello e modifica ordine di WooCommerce |
| Abbonamento di prova a costo zero e scadenza della prova | `trial-subscriptions.php`, cron `cpc_trial_expired` | finché le prove sono abbonamenti WooCommerce Subscriptions |

### Si sposta nel portale .NET

| Funzione | Dove oggi | Come |
|---|---|---|
| Creazione dei 4 webhook (`order.created/updated`, `coupon.created/updated`) | `woocommerce-connector/webhooks.php:2-23` | il portale li crea con `POST /wc/v3/webhooks`, intestati a un utente tecnico (oggi sono legati all'admin che li ha configurati) |
| Stato per campagna, lotto e codice, revisioni, override, lock | `woocommerce-partner-campaigns/management.php` | il portale calcola lo stato effettivo di ogni codice e lo invia già pronto con un solo endpoint di aggiornamento |
| Tag ActiveCampaign "Revolut" con i tentativi | `customer-tags.php:16-87` | il portale ha già le credenziali ActiveCampaign |
| Logica del questionario Revolut (AJAX pubblico) | `landing-questionnaire.php:3-30` | decisione 8: script nella landing e servizio pubblico del portale, che ha digest e stato dei codici e costruisce l'URL di checkout |
| Pagina "Connessione portale" con URL e segreto | `woocommerce-connector/settings.php` | resta solo la modalità del motore (diagnostica, test, operativa) |

### Si elimina

Coda eventi `events`/`events/ack` (nessuno la legge), rotte `capabilities`, `purge`, `consulens-portal/v1/status` e
`/preview` (diagnostica), shortcode legacy `[consulens_partner_trial]` e il suo handler POST, riparazioni e backfill su
`admin_init` (si attivano anche con le chiamate AJAX anonime), WP-CLI `subscriptions-reconcile` dopo l'ultima
riconciliazione, bundle 43139/43148 e prezzo dell'apertura dopo aver verificato ordini e carrelli storici. Si elimina anche il
credito apertura da 50 € sui rinnovi (`credit.php` e la tabella `consulens_partner_credit`): con l'accordo attuale non ci
sono crediti, nemmeno quelli già maturati (decisione 7). Va dismesso
anche il **vecchio CCM**: finché è attivo, il nuovo motore sconti non si accende (`woocommerce-connector/checkout.php:8`).

### Risultato

Un solo plugin, `consulens-partner-adapter`, al posto dei due di oggi e del CCM, versionato in questo repository
insieme al protocollo (decisione 2). Per non cambiare due cose nello stesso giorno, al passaggio ConsulensPartner parla
**lo stesso protocollo di oggi** con i plugin attuali; il plugin ridotto arriva con un rilascio successivo (fase 10).
Correzioni di sicurezza da fare nella stessa occasione:

- **Codici più lunghi, ma non troppo** (decisione del 27/11/2026). Oggi `REV-` + lettera del piano + 6 caratteri
  dall'alfabeto di 32 simboli senza caratteri ambigui. Il limite di 20 errori per IP ogni 10 minuti si aggira cambiando
  IP; per questo servono anche un limite sull'edge (WAF) e codici più lunghi per i lotti nuovi. I codici già
  consegnati restano validi. Prima del primo lotto nuovo il plugin deve accettare il nuovo formato (`cpc_find`,
  `woocommerce-partner-campaigns/storage.php:85`).

  | Caratteri casuali | Esempio | Combinazioni | Tentativi medi con 6.000 codici attivi | IP-giorno necessari col limite di oggi |
  |---|---|---|---|---|
  | 6 (oggi) | `REV-SK7M2QX` | 1,1 miliardi | circa 179.000 | circa 62 |
  | **7 (scelto)** | `REV-SK7M2QX4` | 34 miliardi | circa 5,7 milioni | circa 2.000 |
  | 8 | `REV-SK7M2QX4P` | 1.100 miliardi | circa 183 milioni | circa 64.000 |
  | 10 | `REV-SK7M2QX4P9T` | 1,1 milioni di miliardi | circa 188 miliardi | circa 65 milioni |

  Con 7 caratteri servono in media circa 2.000 "IP-giorno": alla portata di chi usa molti indirizzi. Il limite
  sull'edge (WAF) e un avviso allo staff quando i tentativi falliti crescono restano quindi necessari.
- Niente più AJAX `nopriv` senza nonce, se il questionario passa al portale.
- ID dei prodotti (43109-43112, 43139, 43148) letti da un'opzione, non scritti nel codice.
- Webhook intestati a un utente tecnico.

Lasciare del tutto WooCommerce (vendita diretta con Stripe Checkout) toglierebbe il PHP anche dai flussi partner,
ma cambia il negozio: è un progetto a parte, fuori da questo piano.

## 7. Dati: esportazione CSV e importazione

Il passaggio avviene in un colpo solo (decisione 3): i dati del vecchio portale si esportano in file CSV e
ConsulensPartner li carica con una propria importazione.

**Esportazione.** Uno script SQL per il vecchio database (`strumenti/esporta-portale/`) scrive un file CSV per tabella
con `\copy … TO … CSV HEADER`. Formato: UTF-8, prima riga con i nomi delle colonne, date in ISO 8601 UTC, punto come
separatore dei decimali, colonne JSON come testo JSON, UUID così come sono. All'esportazione non si trasforma nulla: le
conversioni le fa l'importazione, così si può rifare senza toccare il vecchio database.

**Importazione.** È un comando dell'app (`dotnet run --project src/CP.Web -- importa <cartella>`), non una pagina: si
usa una volta sola, su un database vuoto.

- Prima la **prova a vuoto**: legge e valida tutti i file e scrive un rapporto (righe lette, righe scartate con il
  motivo, totali attesi) senza toccare il database.
- Poi l'importazione vera, in una sola transazione: entra tutto o niente. Per rifarla si ricrea il database.
- Ordine, per le chiavi esterne: `collaborators` → `users` → `payout_rules` → `contracts` → `coupons` →
  `coupon_collaborators` → `coupon_platform_links` → `sales` → `commissions` → `leads` → `materials` →
  `partner_campaigns` → `partner_code_deliveries` → `partner_code_batches` → `partner_campaign_codes` →
  `partner_campaign_operations` → `private_files` → `audit_logs` → `webhook_events`.

| Tabella oggi | Destinazione | Attenzione |
|---|---|---|
| `users` | `AspNetUsers` + ruoli e claim | le password sono hash **bcrypt**: un `IPasswordHasher` personalizzato le verifica e le riscrive nel formato di Identity al primo accesso (`SuccessRehashNeeded`), così nessuno deve reimpostarla. `invited` diventa un utente senza password che riceve l'invito, `suspended` un utente disattivato |
| `sessions` | non si importa | tutti rifanno il login una volta |
| `collaborators`, `contracts`, `coupons`, `coupon_collaborators`, `coupon_platform_links`, `sales`, `commissions`, `leads`, `materials` | tabelle con lo stesso contenuto nello schema `partner` | importi a 2 decimali, percentuali a 4; enum salvati come testo; gli UUID restano gli stessi |
| `payout_rules.configuration` (JSON) | regole per prodotto e variante in una tabella propria | è il cuore del calcolo: meglio colonne vere che JSON |
| `materials.collaborator_ids`, `collaborators.portal_permissions` (JSON) | colonne JSON (`Destinatari`, `Sezioni`) | sono elenchi piccoli, letti sempre con il materiale o il collaboratore e mai usati nelle query |
| `sales.external_payload`, `commissions.rule_snapshot`, `audit_logs.before/after` | testo JSON | sono fotografie, non dati da interrogare |
| `private_files` (base64 in una colonna di testo) | file nell'archivio su disco, con la stessa chiave | si controlla che il contenuto abbia la firma attesa (PDF, immagini, Office, zip) e se ne registra l'hash SHA-256 |
| `partner_campaigns`, `partner_code_batches`, `partner_campaign_codes`, `partner_code_deliveries`, `partner_campaign_operations` | tabelle con lo stesso contenuto | `raw_code` (il codice in chiaro) viene cifrato con Data Protection all'importazione |
| `audit_logs` | tutto | |
| `webhook_events` | non si importa (deciso il 30/11/2026) | solo diagnostica: gli eventi elaborati hanno già il contenuto svuotato |

**Controlli dopo l'importazione**, stampati dal comando e salvati in un rapporto:

- righe per tabella uguali a quelle del CSV;
- per ogni beneficiario, mese di competenza e stato, somma delle commissioni uguale al centesimo;
- ogni file dell'archivio leggibile, con l'hash registrato;
- accesso di prova con un utente importato (password bcrypt riconosciuta e riscritta);
- ricalcolo di prova del motore su tutte le vendite, **in sola lettura**, confrontato con le commissioni importate
  (paragrafo 9).

## 8. Fasi

**Per ora si lavora solo in locale** (decisione 1): le fasi 1-7 non richiedono server. Ogni fase finisce con i test
verdi e una prova dell'app in locale. Le dimensioni sono relative (S, M, L).

**Ordine deciso il 30/11/2026:** la produzione viene per ultima. Dopo la fase 7 si prepara la fase 10 (niente PHP nostro, `docs/senza-php.md`), che però si installa comunque dopo il passaggio; poi le fasi 8, 9 e 11 (server, passaggio, dismissione), quando ci sarà il server.

**Revisione della grafica (30/11/2026), prima della pubblicazione:** il portale passa dalla palette blu di ConsulensNew
alla variante grigia (`tema-grigio.css`, stesso criterio del beige di ConsulensHr; pulsanti e logo restano blu) e tutte
le pagine, staff e portale partner, sono ridisegnate con lo schema di ConsulensHr: titolo in alto, intestazione della
scheda con stato e azioni, campi raggruppati in sezioni con titolo, note brevi sotto i campi, pulsanti in fondo a
destra, indicatori numerici nel cruscotto. Comportamento, campi dei moduli e testi controllati dai test invariati.

| Fase | Contenuto | Dimensione |
|---|---|---|
| 0. Decisioni | prese le principali (paragrafo 10); restano il questionario Revolut e le anomalie A1-B2 del paragrafo 5 | S |
| 1. Scheletro **(fatta il 27/11/2026)** | solution, Identity con hasher bcrypt, layout di ConsulensNew, ruoli e permessi, login, "Ricorda accesso", inviti, recupero password, cambio email con conferma (A8), utenti staff, registro attività, limiti per IP e intestazioni di sicurezza, infrastruttura dei test; SQLite in locale. Dettagli in [sviluppo.md](sviluppo.md) | M |
| 2. Anagrafiche **(fatta il 27/11/2026)** | collaboratori e gerarchia, accesso partner con invito (email unica, A8), contratti con PDF firmato e rinnovo tacito (servizio in background ogni ora), regole economiche con righe per prodotto dal catalogo WooCommerce (in sola lettura) o a mano, materiali con controllo dei formati, segnalazioni con invio ad ActiveCampaign in background e possibilità di riprovare; download dei documenti con i permessi controllati sul server (A9). Restano per dopo: l'analisi dei contratti con OpenAI (fase 3), il modulo con cui il partner invia le segnalazioni (fase 6), i ricalcoli delle commissioni quando cambiano contratti, regole e gerarchia (fase 4) | M |
| 3. Integrazioni **(fatta il 27/11/2026)** | client WooCommerce (al massimo 2 richieste insieme, 250 ms tra una e l'altra, letture ritentate sugli errori temporanei, scritture mai) e Stripe (libreria ufficiale); coupon creati nel portale e pubblicati su WooCommerce con la policy `_consulens_*` e i meta del CCM, e su Stripe come codice promozionale (A5 com'è, spiegato nel form); tipo cliente/segnalazione con il predefinito per i lead (A7), i codici SEGNALAZIONE… restano di segnalazione; disattivazione ed eliminazione solo senza storico; sincronizzazione di coupon e collaboratori (una alla volta) che non tocca i coupon governati dal portale; webhook agli stessi indirizzi di prima (`/api/webhooks/woocommerce` e `/api/webhooks/stripe`), firmati, salvati subito ed elaborati in background: i coupon aggiornano il portale, ordini/abbonamenti/pagamenti restano "in attesa del motore" con i dati, gli altri eventi si chiudono e i dati si cancellano; pagina Integrazioni con verifica delle connessioni, sincronizzazione ed eventi da riprovare; analisi dei PDF dei contratti con OpenAI che propone una regola per prodotto da controllare. Restano per la fase 4: il ricalcolo delle commissioni quando cambia un coupon e le vendite che bloccano l'eliminazione. In locale si prova con un WooCommerce di prova e Stripe in modalità test (i webhook arrivano con un tunnel o con la Stripe CLI) | M |
| 4. Motore commissioni **(fatta il 30/11/2026)** | motore in `CP.Domain/Vendite` come funzione pura (`MotoreCommissioni`), porting riga per riga di `sales.ts` con le correzioni decise: A1 (i rimborsi Stripe sono un dato della vendita che la sincronizzazione non tocca), A2 (ordine in sospeso: commissioni sospese, riprendono senza riapprovare; escluse da approvazioni, pagamenti e mensili), A3 (percentuale sul totale di riga senza IVA e spedizione, anche Stripe), A4 (le corrette a mano non si toccano), A6 (la sincronizzazione prende anche i rinnovi ereditati e tiene un elenco di vendite da riprovare), A7 (lead dal tipo del coupon); decorrenze e anniversari degli abbonamenti, regole per prodotto con fatturazione automatica, rete, riattribuzione, rettifiche delle pagate una sola volta per evento; vendite registrate da webhook e sincronizzazione (una vendita si salva insieme alle sue commissioni: se il calcolo fallisce non si salva nulla e l'errore resta sull'evento o tra le vendite da riprovare); ricalcoli automatici quando cambiano coupon, contratti (anche rinnovo tacito ed eliminazione), regole e superiori, più il ricalcolo storico di un coupon; pagine Vendite, Commissioni (approvazione e pagamento in blocco, manuali, eliminazione), Attribuzione abbonamenti in due passi, pagamenti mensili con anteprima; avvisi B1 con numero e totale delle commissioni che si annulleranno; `Motore:Sospeso` per il passaggio. Restano per la fase 7: il confronto riga per riga con il motore attuale sui dati importati e il ricalcolo controllato A3 delle commissioni in attesa (rapporto, poi applicazione) | L |
| 5. Campagne partner **(fatta il 30/11/2026)** | campagne Revolut con il protocollo del plugin attuale 0.6.16 (`wc/v3/consulens-campaigns/…`: `capabilities`, `batches`, `batches/{id}`, `manage`, `codes/{id}/activate` e `revoke`); lotti fino a 500 codici per piano (`REV-S/L/P/M/U` + 6 caratteri, decisione 6), unici anche tra lotti, testo cifrato con Data Protection e mai nel registro, a WooCommerce solo le impronte SHA-256; coda delle modifiche (attiva, disattiva, elimina, ripristina, modifica) con revisione, una sola in attesa per campagna (indice univoco al posto dell'advisory lock), conferma di WooCommerce prima di valere, riprova idempotente, rifiuti definitivi su 400/409/422; consegne con quantità per piano generate e sincronizzate a blocchi da 500, interrompibili e riprendibili, CSV per Revolut; utilizzi letti dal plugin (prove, clienti, piani) salvati in colonne; prove e acquisti con filtri e paginazione (A10) ed esportazione inglese; recupero dei vecchi codici da CSV tutto-o-niente. Sempre il 30/11/2026, con il nuovo accordo con Revolut (decisione 7), tolti il report dei crediti, la colonna del credito e la scelta del beneficio | M |
| 6. Portale partner **(fatta il 30/11/2026)** | il partner entra dalla home nel proprio portale (`/Portale`) con le sezioni abilitate sul profilo, controllate sul server anche per i download (A9): cruscotto con coupon da copiare, link di tracciamento, totali e retrocessioni dirette solo approvate o pagate, mai quelle sospese (A2) né i calcoli interni, nome del cliente solo per le proprie vendite; rete con collaboratori collegati, conversioni e movimenti di rete; lead con il modulo di segnalazione (coupon lead del partner, servizi presi dalle righe della regola più "Altro / da definire", note interne non visibili) e l'elenco delle segnalazioni inviate; listino servizi dal catalogo WooCommerce con prezzo, SKU, link alla pagina del prodotto e prezzo con lo sconto del coupon clienti (prodotti esclusi segnalati); materiali con ricerca e categorie; contratto con dati, rinnovi, PDF firmato e condizioni economiche per prodotto e fatturazione. Elenchi paginati (A10). Il partner senza collaboratore collegato vede "Profilo non collegato"; senza cruscotto va alla prima sezione abilitata. Il super amministratore apre l'anteprima del portale dalla scheda del collaboratore (`/Portale?collaboratore=…`, con banner; una segnalazione inviata dall'anteprima va al partner, mentre il registro attività riporta l'amministratore); lo staff non ha l'anteprima | M |
| 7. Esportazione e importazione **(strumenti pronti il 30/11/2026; mancano le prove su un'esportazione vera)** | esportazione in `strumenti/esporta-portale` (`esporta.mjs` con il driver del vecchio portale, oppure `esporta.sql` con psql): 18 tabelle in CSV più `conteggi.csv`, solo letture in una transazione READ ONLY con una sola fotografia; non si esportano `sessions`, `integration_sync_state` e `webhook_events`. Comandi dell'app (`dotnet run --project src/CP.Web -- …`): `importa <cartella> --prova` (rapporto con righe attese, lette, importabili e scartate, motivi e avvisi, senza toccare il database), `importa <cartella>` (solo su database vuoto e senza scarti: file nell'archivio con firma e SHA-256, tutto il resto in una transazione, utenti con l'hash bcrypt riscritto al primo accesso, codici Revolut cifrati; poi ricontrolla righe, somme delle commissioni per beneficiario, mese e stato e file), `confronta-motore` (ricalcolo in sola lettura di tutte le vendite confrontato con le commissioni importate, in CSV) e `ricalcola-in-attesa [--applica]` (ricalcolo controllato A3 con importi prima e dopo; per Stripe rilegge la base senza IVA, che il vecchio portale non salvava). Istruzioni in `strumenti/esporta-portale/README.md`. Prima prova su un'esportazione vera (30/11/2026): 902 righe in 18 tabelle, tutte convertibili tranne un file; importazione su un database di prova con tutti i controlli a posto (righe, 1.453,63 € di commissioni per beneficiario, mese e stato, file); confronto col motore su 54 vendite con **0 differenze da spiegare** e 17 informative su commissioni manuali o eliminate che il motore non tocca (A4); nessuna commissione in attesa, quindi il ricalcolo A3 oggi non cambia nulla. Il contratto PART-2026-6 aveva un PDF firmato digitalmente (`.p7m`, CAdES) caricato come `.pdf`: dal 30/11/2026 i contratti accettano anche i `.p7m` (caricamento, download come `.pdf.p7m`, analisi del PDF contenuto, importazione), con la prova a vuoto ora senza scarti. Aperto: i PDF di PART-2025-3, PART-2026-19 e PART-2026-20 non sono nel database né nella cartella `storage` locale (forse nella cartella `storage/contracts` del server) | M |
| 8. Server di produzione | IIS e SQL Server come ConsulensNew, archivio su disco fuori dal sito, segreti nelle variabili d'ambiente, HTTPS; pool dell'applicazione sempre attivo, perché i servizi in background (pagamenti mensili, rinnovi, coda webhook) si fermano se IIS spegne l'app per inattività. **Preparato senza server il 30/11/2026**: l'importazione del passaggio apriva la transazione fuori dalla strategia di esecuzione e su SQL Server sarebbe fallita al primo salvataggio (corretta; ora i test applicano la stessa regola anche su SQLite); il modello rispetta i limiti di SQL Server su indici e cascate (test); webhook e script della landing usano `App:UrlPubblico`. Restano le migrazioni, da creare con il server | S |
| 9. Passaggio | il giorno del passaggio (paragrafo 9) | S |
| 10. Niente PHP nostro | decisione del 30/11/2026: al posto del plugin ridotto, nel negozio restano WooCommerce, WooCommerce Subscriptions e un solo plugin nostro per lo sconto per prodotto e quello dei rinnovi in un unico codice, e il portale fa tutto il resto via API (coupon e codici Revolut nativi, attribuzioni e decorrenze dei rinnovi, webhook creati e filtrati dal portale, questionario nella landing); disattivazione dei due plugin nostri e del CCM, dopo il passaggio. Progetto e sotto-fasi in `docs/senza-php.md` | L |
| 11. Dismissione | vecchio portale spento con il database conservato per qualche settimana, backup finale, rotazione di tutte le chiavi (WooCommerce, Stripe, SMTP, ActiveCampaign, OpenAI), chiusura del progetto Node su SiteGround | S |

## 9. Come si verifica che le commissioni tornino

È la parte con più rischio: il motore attuale (`lib/integrations/sales.ts`, 922 righe) decide quanto viene pagato.

1. **Porting senza cambiare logica.** Il motore diventa funzioni pure in `CP.Domain`, con i casi di
   `tests/*.test.ts` riscritti in xUnit come specifica. Se durante il porting emerge un comportamento dubbio, non si
   corregge di nascosto: si mostra con un esempio numerico e si decide insieme.
2. **Confronto su dati veri.** Dopo un'importazione di prova si rilancia in sola lettura il calcolo di tutte le
   vendite con il motore nuovo e si confrontano le commissioni con quelle importate: vendita, beneficiario, importo,
   stato, fase. Ogni differenza va spiegata prima di proseguire. Lo script `scripts/audit-historical-commissions.mjs`
   del vecchio repository (atteso contro effettivo, in CSV e JSON) è un buon punto di partenza per il confronto.
3. **Prova generale.** Prima del giorno vero si ripete l'intero passaggio (esportazione, importazione, controlli) su
   un'esportazione recente, misurando quanto dura.
4. **Il giorno del passaggio.**
   1. Si bloccano le modifiche dello staff nel vecchio portale e il suo job dei pagamenti mensili.
   2. I webhook di WooCommerce e Stripe si puntano a ConsulensPartner, che li salva in coda **senza elaborarli** finché
      l'importazione non è finita. Così nessun ordine arrivato nel frattempo va perso: WooCommerce non riconsegna gli
      eventi persi e la sincronizzazione non recupera i rinnovi con attribuzione ereditata (anomalia A6).
   3. Esportazione CSV, importazione, controlli.
   4. Ricalcolo controllato delle commissioni in attesa con la nuova base (anomalia A3): rapporto con importo vecchio
      e nuovo, poi applicazione su conferma.
   5. Si avvia l'elaborazione della coda e si controllano le prime vendite arrivate.
   6. Il dominio `collaborazioni.consulens.online` passa al nuovo server.

   Se i controlli non tornano si resta sul vecchio portale: si ripuntano i webhook e gli ordini arrivati nel
   frattempo, elencati dalla coda di ConsulensPartner, si recuperano con la sincronizzazione del vecchio portale.

## 10. Decisioni

Prese il 27/11/2026:

1. **Hosting e database**: come ConsulensNew, IIS su server Windows con SQL Server, ma più avanti. Per ora solo in
   locale, su SQLite.
2. **Plugin PHP**: un solo plugin ridotto, `consulens-partner-adapter`, con un rilascio successivo al passaggio. **Cambiata il 30/11/2026**: niente plugin ridotto; il portale fa tutto con le API di WooCommerce e resta un solo plugin nostro per lo sconto diverso per prodotto e per rinnovo in un unico codice (`docs/senza-php.md`, `wordpress/`).
3. **Passaggio**: in un colpo solo, con esportazione CSV dal vecchio portale e importazione in ConsulensPartner.
4. **Repository**: GitHub personale, come ConsulensHr, ramo `main`.
5. **Anomalie** (paragrafo 5): si correggono A1, A2, A3, A4, A6, A7, A8, A9 e A10; restano come oggi A5 e B1; B2 non
   approvata. Il dettaglio con gli esempi è nella tabella "Decisioni sulle anomalie".
6. **Codici delle campagne**: 7 caratteri casuali per i lotti nuovi (`REV-SK7M2QX4`), con limite sull'edge. Precisazione
   del 30/11/2026: il plugin attuale (0.6.16, `storage.php:85`) accetta solo 6 caratteri, quindi fino al plugin ridotto
   della fase 10 il portale genera codici da 6 (`Campagne:LunghezzaCodici` = 6) e passa a 7 quando il plugin li accetta.
   Aggiornamento del 30/11/2026: senza PHP nostro i codici diventano coupon nativi senza limite ai tentativi, quindi i lotti
   nuovi avranno 10 caratteri casuali (`docs/senza-php.md`).

Presa il 30/11/2026:

7. **Crediti Revolut**: con il nuovo accordo con Revolut ogni codice dà diritto solo alla prova gratuita e l'apertura
   della partita IVA è sempre gratuita, per tutti i piani. Non esistono più crediti: il portale non li legge né li
   mostra (tolti il report "Crediti Revolut" e la colonna del credito in "Prove e acquisti") e non si sceglie più il
   beneficio dei lotti e dei codici (la fascia base/premium si ricava dal piano solo perché il plugin 0.6.16 la richiede).
   Si annullano anche i crediti già maturati con l'offerta precedente, cioè con l'apertura pagata 50 €: con rate da 36 €
   imponibili il cliente non avrà più 36 € di sconto sulla prima rata e 14 € sulla seconda, ma pagherà 36 € + 36 €. Il
   fase 10 disattiva i plugin nostri, credito compreso (`docs/senza-php.md`); **fino ad allora il plugin 0.6.16 continua a scalarli dai rinnovi**.

8. **Questionario Revolut** (30/11/2026): passa al portale. La landing incorpora un piccolo script che chiede al portale
   di verificare il codice e di costruire il link al checkout; nel negozio non restano shortcode né widget
   Elementor. Conseguenze accettate: la landing dipende dal portale acceso e il portale espone un servizio pubblico
   protetto (limiti per indirizzo, CORS solo dal dominio della landing). **Fatto il 30/11/2026** (sotto-fase 10e,
   `docs/senza-php.md`): vale dal giorno del cambio, con le campagne in modalità nativa.

10. **Link di tracciamento** (30/11/2026): non più quelli del CCM nel negozio (`consulens.online/go/<slug>/`), ma una
    struttura nuova nel portale (`/l/<slug>`) che conta i clic e porta al negozio con i parametri UTM del collaboratore.
    Un ordine arrivato dal link **senza coupon partner vale come il coupon del collaboratore**: esempio, piano da 300 €
    comprato dal link di Mario senza codice → 30 € a Mario (10%) e la retrocessione di rete ai superiori, come con il
    suo codice; il cliente però non ha avuto lo sconto. Un coupon nell'ordine vince sempre sul link. Dettagli in
    `docs/senza-php.md`.

Ancora aperta:

9. **Server di produzione**: gli stessi server di ConsulensNew (.20/.21) o uno dedicato. Si decide alla fase 8.

## 11. Cosa non portiamo

- Crediti Revolut dell'apertura P.IVA: report "Crediti Revolut", colonna del credito, scelta del beneficio (decisione 7).
- Codice morto: `app/chatgpt-auth.ts` e `hooks/use-mobile.ts` (non importati da nessun file), l'editor generico
  `AdminEditor` ("salvataggio non ancora collegato"), il ramo `preservedStatus` del motore, il permesso `sales` che
  l'interfaccia non permette di assegnare.
- Gli script di correzione dei dati storici (`repair-sos-installments`, `rewrite-sos-paid`, `correct-sos-lead-amounts`,
  `apply-installment-corrections`, `stage-woo-migration`, `finalize-woo-migration`…): restano nel vecchio repository
  come archivio.
- Il file unico dell'interfaccia: in ConsulensPartner ogni sezione ha il suo controller e le sue viste.
- Le scritture dentro le richieste di lettura, i limiti di tentativi in memoria, i file in base64 dentro colonne di testo.
