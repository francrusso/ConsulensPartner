# Esportazione e importazione del vecchio portale

Il passaggio porta i dati del vecchio portale (Next.js + PostgreSQL) in ConsulensPartner in un colpo solo (paragrafi 7
e 9 di `docs/piano-migrazione.md`). Si fa in quattro passi; i primi tre si possono ripetere quante volte serve su un
database di prova.

## 1. Esportazione (solo letture)

Due modi equivalenti, entrambi in una transazione `READ ONLY` con una sola fotografia del database: le tabelle sono
coerenti tra loro anche se il vecchio portale è acceso.

Con Node, dalla cartella del vecchio portale (usa il driver `postgres` già installato lì e la `DATABASE_URL` di
`.env.local`):

```bash
node --env-file=.env.local ~/Desktop/coding/ConsulensPartner/strumenti/esporta-portale/esporta.mjs ~/esportazione-portale
```

Con `psql`, dalla cartella in cui scrivere i file:

```bash
psql "$DATABASE_URL" -f ~/Desktop/coding/ConsulensPartner/strumenti/esporta-portale/esporta.sql
```

Escono 18 file CSV (uno per tabella) più `conteggi.csv` con le righe di ogni tabella. Non si esportano `sessions` (tutti
rifanno il login una volta), `integration_sync_state` e `webhook_events` (diagnostica: gli eventi elaborati hanno già il
contenuto svuotato).

**I file contengono dati personali, gli hash delle password e i codici Revolut in chiaro**: tenerli fuori da cartelle
sincronizzate e cancellarli dopo l'importazione.

## 2. Prova a vuoto

Legge, converte e controlla tutto senza toccare il database, e scrive `rapporto-prova.txt` nella cartella
dell'esportazione: righe attese, lette, importabili e scartate per tabella, il motivo di ogni scarto e gli avvisi.

```bash
dotnet run --project src/CP.Web -- importa ~/esportazione-portale --prova
```

In locale `dotnet run` usa la stringa di connessione degli user-secrets, cioè il database con i dati di prova: per
l'importazione vera conviene un database a parte, indicato per quella sola esecuzione.

```bash
ConnectionStrings__Default="Data Source=App_Data/partner-importato.db" dotnet run --project src/CP.Web -- importa ~/esportazione-portale --prova
```

## 3. Importazione

Solo su un database senza dati (le tabelle si creano all'avvio). Se c'è anche una sola riga scartata non parte. Scrive
prima i file nell'archivio e poi tutto il resto in una transazione: entra tutto o niente. Alla fine ricontrolla righe
per tabella, somme delle commissioni per beneficiario, mese e stato al centesimo, e SHA-256 dei file.

```bash
ConnectionStrings__Default="Data Source=App_Data/partner-importato.db" dotnet run --project src/CP.Web -- importa ~/esportazione-portale
```

Gli utenti tengono la loro password: l'hash bcrypt viene riconosciuto al primo accesso e riscritto nel formato di
Identity. Gli invitati restano senza password (si rimanda loro l'invito), i sospesi restano disattivati.

## 4. Confronto con il motore e ricalcolo controllato

Il confronto ricalcola tutte le vendite con il motore nuovo **in sola lettura** e scrive in un CSV ogni differenza
rispetto alle commissioni importate. Ogni differenza va spiegata prima del passaggio (A3, A2, A7 o un errore).

```bash
dotnet run --project src/CP.Web -- confronta-motore --rapporto confronto.csv
```

Il ricalcolo controllato delle commissioni ancora in attesa (anomalia A3) prima mostra cosa cambierebbe, poi si applica
su conferma. Per le vendite Stripe rilegge la base senza IVA da Stripe (serve `Stripe:ChiaveSegreta`), perché il vecchio
portale non la salvava.

```bash
dotnet run --project src/CP.Web -- ricalcola-in-attesa --rapporto ricalcolo.csv
```

```bash
dotnet run --project src/CP.Web -- ricalcola-in-attesa --applica --rapporto ricalcolo-applicato.csv
```

## Cosa cambia nei dati

- File privati: da `contracts/…` e `materials/…` (base64 nel database) all'archivio su disco, in `contratti/…` e
  `materiali/…`, con la firma del formato controllata. Un contratto firmato digitalmente (`.p7m`) caricato come `.pdf`
  si riconosce dalla busta firmata e prende l'estensione `.p7m`.
- Codici Revolut: il testo in chiaro (`raw_code`) si cifra con Data Protection; si controlla che corrisponda
  all'impronta.
- Vendite WooCommerce: righe, decorrenze e attribuzioni si leggono dalla fotografia compatta; la base A3 è il totale
  delle righe. Vendite Stripe: la quota rimborsata viene dalle commissioni del vecchio motore (`refundRatio`).
- Commissioni: tipo (diretta, rete, rettifica, manuale), fase e dettaglio del calcolo dal `rule_snapshot`.
- Coupon: la data di inizio validità (`valid_from`) non esiste in ConsulensPartner; un coupon che partirebbe nel futuro
  compare negli avvisi.
- Segnalazioni: entrano come "non inviate" ad ActiveCampaign, così non si rimandano.
- Crediti Revolut: non si leggono (decisione 7).
