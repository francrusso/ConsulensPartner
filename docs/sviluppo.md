# Guida allo sviluppo

Come avviare il progetto, configurarlo e lanciare i test. Il piano complessivo è in
[piano-migrazione.md](piano-migrazione.md).

## Requisiti

- .NET SDK 10 (`dotnet --version` ≥ 10.0).
- Nient'altro per lavorare in locale: il database è SQLite, in un file. SQL Server serve solo per provare il provider
  della produzione (vedi sotto).

## Avvio in locale

Una volta sola, negli user-secrets (mai in `appsettings.json`):

```bash
dotnet user-secrets set "ConnectionStrings:Default" "Data Source=App_Data/partner.db" --project src/CP.Web
```

```bash
dotnet user-secrets set "Seed:Amministratore:Email" "tua-email@esempio.it" --project src/CP.Web
```

```bash
dotnet user-secrets set "Seed:Amministratore:Password" "una-password-di-almeno-12-caratteri-con-simbolo!" --project src/CP.Web
```

Poi:

```bash
dotnet run --project src/CP.Web
```

**Finché non ci sono le migrazioni** (arrivano con la messa in produzione), su SQLite lo schema si crea solo quando il file
del database non esiste: dopo un aggiornamento che cambia lo schema, sposta o cancella `src/CP.Web/App_Data/partner.db`
(insieme ai file `-wal` e `-shm` accanto) e riavvia.
Il super amministratore indicato negli user-secrets si ricrea da solo.

L'app risponde su http://localhost:5310. Al primo avvio crea il database `src/CP.Web/App_Data/partner.db` (escluso da
git), i ruoli e il super amministratore indicato. Senza `Seed:Amministratore:Password` il super amministratore nasce
come un invito: la password si sceglie da "Password dimenticata?" (con le email spente il link finisce nel log).

## Configurazione

| Chiave | A cosa serve |
|---|---|
| `ConnectionStrings:Default` | `Data Source=…` = SQLite in locale; altrimenti SQL Server (es. `Server=…;Database=ConsulensPartner;…`). Obbligatoria. |
| `Seed:Amministratore:Email`, `Password`, `Nome` | Super amministratore creato all'avvio se non esiste (ha anche il ruolo Staff). |
| `Email:Host`, `Porta` (587), `Ssl` (true), `Utente`, `Password`, `Mittente`, `NomeMittente` | Server SMTP per inviti, recupero password e cambio email. Senza `Host` e `Mittente` le email sono spente e i link compaiono a schermo (inviti) o nel log (recupero). `System.Net.Mail` non supporta il TLS implicito della porta 465: usare la 587 (STARTTLS). |
| `App:UrlPubblico` | Indirizzo pubblico del portale, usato nei link delle email, come indirizzo dei webhook creati dal portale (se non c'è `WooCommerce:IndirizzoWebhook`) e nello script del questionario da incollare nella landing. In produzione è obbligatorio di fatto: non ci si fida dell'header `Host`. |
| `Database:ApplicaMigrazioni` | `true` = prepara lo schema all'avvio anche fuori da Development. |
| `Archivio:Percorso` | Cartella dei documenti caricati (PDF dei contratti, materiali), fuori da `wwwroot`. Predefinita: `src/CP.Web/App_Data/archivio`. |
| `WooCommerce:Url`, `ChiaveConsumatore`, `SegretoConsumatore` | API REST di WooCommerce (https), con una chiave di un utente che gestisce WooCommerce in lettura e scrittura: catalogo dei prodotti (in memoria 30 minuti), pubblicazione dei coupon, sincronizzazione di coupon e collaboratori. Senza, i prodotti si aggiungono a mano e i coupon non si pubblicano su WooCommerce. Chiave e segreto solo negli user-secrets. |
| `WooCommerce:SegretoWebhook` | Segreto dei webhook di WooCommerce verso `/api/webhooks/woocommerce` (almeno 16 caratteri). Senza, i webhook rispondono 503. I webhook li crea il portale: Integrazioni → Verifica le connessioni → «Crea o riattiva i webhook» (fase 10d). |
| `Link:Destinazioni` | Dove portano i link di tracciamento `/l/<slug>/<chiave>`: chiave → indirizzo, es. `"home": "https://consulens.online/"`, `"prezzi": "https://consulens.online/prezzi/"`. Vuoto: home e /prezzi/ di `WooCommerce:Url`. Solo indirizzi HTTPS configurati: nessun reindirizzamento verso indirizzi scelti da chi clicca. |
| `Questionario:Origini` | Siti da cui la landing può chiamare il questionario Revolut del portale (CORS), es. `["https://consulens.online"]`. Vuoto: il sito del negozio (`WooCommerce:Url`). Solo in modalità campagne `Nativa`. |
| `WooCommerce:IndirizzoWebhook` | Indirizzo pubblico a cui il negozio consegna i webhook creati dal portale, es. `https://partner.esempio.it/api/webhooks/woocommerce`. Vuoto: quello del portale come lo si sta usando. HTTPS, oppure HTTP solo sul computer stesso. |
| `Stripe:ChiaveSegreta`, `SegretoWebhook` | Chiave segreta di Stripe (`sk_test_…` in locale) per i codici promozionali e la sincronizzazione; segreto dell'endpoint `/api/webhooks/stripe` (`whsec_…`). In locale i webhook arrivano con `stripe listen --forward-to localhost:5310/api/webhooks/stripe`. |
| `Analisi:Fornitore`, `Url` (`https://openrouter.ai/api/v1`), `Modello` (`google/gemma-4-31b-it:free`), `ModelliRiserva` (`google/gemma-4-26b-a4b-it:free,nvidia/nemotron-3.5-super-vl:free`, solo OpenRouter: provati in ordine se il principale è limitato), `Chiave`, `MassimoCaratteri` (120000) | Chi legge i contratti per proporre le retrocessioni (regola per prodotto). `Compatibile` = qualsiasi servizio con le API Chat Completions: di base Gemma 4 31B gratuito via OpenRouter (account gratuito, chiave da openrouter.ai/keys; i modelli gratuiti vanno abilitati in Settings → Privacy, hanno un limite di letture al giorno, il fornitore può registrare il testo inviato e l'elenco dei gratuiti cambia nel tempo: openrouter.ai/models?max_price=0). Kimi su OpenRouter è a consumo (`moonshotai/kimi-k2.6`, circa 1 centesimo a contratto al 30/11/2026). Vanno bene anche le API di Moonshot (`https://api.moonshot.ai/v1`, a consumo) o un modello locale con Ollama (`http://localhost:11434/v1`, senza chiave, i contratti non escono dal server). Il portale estrae il testo dal PDF (anche da un `.p7m`) e manda solo quello; di una scansione manda le immagini delle pagine (al massimo 20 pagine e 15 MB), quindi serve un modello che legge le immagini, come Gemma 4. `OpenAI` = la lettura a pagamento qui sotto. Senza `Fornitore` vale OpenAI se ha la chiave, altrimenti il compatibile. La chiave solo negli user-secrets. |
| `OpenAI:Chiave`, `Modello` (`gpt-6-astra`) | Analisi dei PDF dei contratti con OpenAI (a pagamento), che legge anche le scansioni. Senza nessun fornitore configurato il riquadro "Compila dal PDF" non compare. |
| `Motore:Sospeso` | `true` durante il passaggio dal vecchio portale: i webhook di ordini e pagamenti si salvano "in attesa" con i loro dati e non si elaborano. Tornato a `false` (e riavviata l'app), dalla pagina Integrazioni si rimettono in coda. |
| `Motore:VenditeDal` | Data della prima sincronizzazione delle vendite (come `SYNC_SINCE`): senza, la prima sincronizzazione WooCommerce legge tutti gli ordini e quella Stripe tutte le sessioni e le fatture. Poi WooCommerce riparte dall'ultima sincronizzazione meno 7 giorni. |
| `Campagne:Modalita` (`Plugin`), `Campagne:LunghezzaCodici` | `Plugin`: il protocollo dei plugin di oggi (Consulens Partner Campaigns 0.6.16), codici da 6 caratteri. `Nativa`: senza PHP nostro (fase 10, `docs/senza-php.md`), ogni codice è un coupon nativo di WooCommerce creato e allineato dal portale, codici da 10 caratteri, prove e conversioni lette dagli ordini; si passa a `Nativa` solo il giorno in cui si disattivano i plugin. `LunghezzaCodici` cambia la lunghezza (da 6 a 12). |
| `PagamentiMensili:CollaboratoreId`, `Attivi` | Collaboratore le cui commissioni da pagare si segnano pagate dal giorno 10 per i mesi precedenti (come `MONTHLY_PAID_COLLABORATOR_ID`). Senza `Attivi` = true si registra solo a mano dalla pagina Commissioni, dove c'è l'anteprima. Non sposta denaro. |
| `ActiveCampaign:Url`, `Chiave` | Account ActiveCampaign (`https://nome.api-usN.com`) per le segnalazioni: contatto aggiornato e tag `leadCollaborazioni`, che deve già esistere. Senza, le segnalazioni restano "non riuscite" e si possono rimandare. |

### SQL Server in locale (facoltativo)

Per provare il provider della produzione basta un SQL Server in Docker e la stringa di connessione negli user-secrets:

```bash
dotnet user-secrets set "ConnectionStrings:Default" "Server=localhost,1433;Database=ConsulensPartner;User Id=sa;Password=LA-TUA-PASSWORD;TrustServerCertificate=True" --project src/CP.Web
```

Le migrazioni per SQL Server nascono con la messa in produzione (fase 8 del piano): fino ad allora, su un database
SQL Server vuoto, lo schema si crea dal modello all'avvio in sviluppo.

## Accessi

- **Ruoli**: `Amministratore` (super amministratore, ha anche `Staff`), `Staff`, `Partner`.
- **Permessi dello staff**: claim `cp:permesso` in `AspNetUserClaims`, uno per sezione (`PermessoStaff`). Ogni sezione del
  back office si protegge con `[Authorize(Policy = Policy.Commissioni)]` e simili; il super amministratore passa sempre.
  Utenti dello staff e registro attività: `[Authorize(Roles = Ruoli.Amministratore)]`.
- **Password**: almeno 12 caratteri con maiuscola, minuscola, numero e simbolo (regola del vecchio portale). Blocco di
  15 minuti dopo 5 tentativi sbagliati; in più, per indirizzo IP, al massimo 30 login ogni 15 minuti e 10 richieste di
  recupero all'ora.
- **Sessione**: cookie `cp.auth` di 12 ore rinnovate mentre si lavora; con "Ricorda accesso" 30 giorni. Un utente
  disattivato, con permessi cambiati o con la password cambiata perde le sessioni aperte entro 5 minuti.
- **Link**: inviti 3 giorni; "Password dimenticata?" 20 minuti; conferma della nuova email 3 giorni. Ogni link vale una volta.
- **Password del vecchio portale**: gli hash bcrypt importati si verificano con `HasherPassword` e al primo accesso
  riuscito Identity li riscrive nel proprio formato. Nessuno deve reimpostare la password.
- **Registro attività**: `RegistroAttivita` scrive chi ha fatto cosa, con prima e dopo in JSON (tabella `Registro`).

## Servizi in background

| Servizio | Cosa fa |
|---|---|
| `RinnoviContratti` | All'avvio e ogni ora rinnova tacitamente i contratti scaduti (prima succedeva a ogni apertura della pagina dei dati). |
| `InvioSegnalazioni` | Manda ad ActiveCampaign le segnalazioni in coda; all'avvio riprende quelle rimaste in attesa. |
| `ElaborazioneWebhook` | Elabora uno alla volta gli eventi salvati dai webhook (coupon, ordini, pagamenti, rimborsi); all'avvio riprende quelli non ancora elaborati. Gli errori restano sull'evento e si riprovano dalla pagina Integrazioni. |
| `PagamentiMensiliAutomatici` | Con `PagamentiMensili:Attivi` = true, ogni ora segna pagate le commissioni scadute del collaboratore configurato. |
| `InvioCodaEmail` | Spedisce le email in coda (inviti, link, avvisi). |

Nei test (`Testing`) non partono da soli: i test li chiamano quando servono. Sul server IIS il pool dell'applicazione deve
restare sempre attivo, altrimenti si fermano quando nessuno usa il sito.

## Passaggio dal vecchio portale

Esportazione del vecchio database, importazione con prova a vuoto, confronto con il motore e ricalcolo controllato: istruzioni in [strumenti/esporta-portale/README.md](../strumenti/esporta-portale/README.md). I comandi `importa`, `confronta-motore` e `ricalcola-in-attesa` usano i servizi dell'app ma non avviano il sito. In locale conviene un database a parte per l'importazione (`ConnectionStrings__Default="Data Source=App_Data/partner-importato.db"`), perché quello degli user-secrets ha i dati di prova e l'importazione parte solo su un database vuoto.

## Test

```bash
dotnet test ConsulensPartner.sln
```

- `tests/CP.Tests/Domain`: regole pure (permessi, voci di registro, hash delle password).
- `tests/CP.Tests/Web`: l'app completa in memoria (`AppFactory`) su SQLite, con le email finte (`EmailFinte`).
  `factory.CreaAmministratore(email)`, `CreaStaff(email, permessi…)` e `CreaUtente(...)` creano gli utenti,
  `client.Accedi(email)` fa il login, `client.InviaForm(pagina, azione, campi)` legge il token antiforgery e invia il
  form. Gli errori del server finiscono in `factory.ErroriServer`.
- **Come SQL Server, anche su SQLite.** L'`AppFactory` usa una strategia di esecuzione "con nuovi tentativi"
  (`TentativiComeSqlServer`), come `EnableRetryOnFailure` in produzione: una transazione aperta a mano fuori da
  `CreateExecutionStrategy()` fa fallire il test, invece di fallire solo sul server. Per le transazioni c'è
  `db.InTransazioneAsync(...)`. `tests/CP.Tests/Infrastructure/SqlServerModelloTests.cs` genera lo script di
  creazione per SQL Server e controlla sul modello i limiti che SQLite non ha: niente indici o chiavi su colonne
  `(max)` e niente percorsi doppi o circolari di cancellazioni a cascata.
- `wordpress/test`: il plugin PHP, con `node wordpress/test/esegui.mjs` (vedi `wordpress/README.md`).

## Regole del progetto

Le stesse di ConsulensHr:

- **Lingua**: codice, nomi di dominio, commenti e messaggi in italiano.
- **Build severa**: `TreatWarningsAsErrors` per tutti i progetti; versioni dei pacchetti in `Directory.Packages.props`.
- **Regole di business nel dominio**, con `DomainException`; i controller usano `Prova(...)` di `AppController`.
- **Grafica**: i file di `wwwroot/assets` sono quelli di ConsulensNew, presi invariati dalla copia di ConsulensHr (stessa
  versione su cui è costruito il layout). Come in ConsulensHr la palette è in un solo file caricato per ultimo,
  `assets/css/tema-grigio.css`: cornice grigio chiaro, contenuto bianco, testi antracite, stati colorati, pulsanti blu
  scuro (#244A81) e logo Consulens originale. Gli stili propri sono in `wwwroot/css/site.css`, con i colori dai token del tema. Le pagine seguono lo
  schema di ConsulensHr (modello: `Views/Collaboratori/Scheda.cshtml`): titolo in `breadcrumb-titolo`, elenchi con
  `customer-directory`, `invoice-filter-bar`, `filtro-stati` e `customer-actions`; schede con `intestazione-scheda`;
  campi in sezioni `sezione-profilo` con `titolo-sezione-profilo` e griglia `campi-profilo`; valori in sola lettura con
  `valori-profilo`; stati come `badge-stato` con `pallino-stato`; pulsanti del form in `azioni-modulo`.
- **Segreti** solo negli user-secrets o nelle variabili d'ambiente; documenti caricati e file importati mai nel repository.
- **Importi e SQLite**: SQLite non somma né ordina i `decimal` nel database; le somme si fanno in memoria dopo aver letto
  gli importi (vale anche su SQL Server, quindi un solo codice).
- **Bootstrap del tema**: niente classi `*-subtle` (non esistono in questa versione) e niente `d-flex` sugli elementi che
  si nascondono con l'attributo `hidden` (lo annulla).
- **Calcoli economici**: ogni cambiamento al motore delle commissioni si decide prima con un esempio numerico (vedi il
  paragrafo 5 del piano) e diventa un test in `MotoreCommissioniTests`.
