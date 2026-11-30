# Consulens Partner

Piattaforma Consulens per partner, affiliati e influencer: collaboratori e gerarchia, contratti e regole economiche,
coupon WooCommerce e Stripe, vendite attribuite, commissioni e retrocessioni di rete, pagamenti, campagne partner con
codici, lead, materiali. Sostituisce il portale affiliazioni in Next.js (`collaborazioni-consulens/portale-affiliazioni-consulens`).

**Stato**: fasi 1 e 2 del piano completate in locale: accesso, inviti, recupero password, utenti dello staff con permessi,
registro attività; collaboratori e accesso partner, contratti con PDF firmato e rinnovo tacito, regole economiche,
materiali, segnalazioni con ActiveCampaign. Le altre sezioni del vecchio portale arrivano con le fasi successive.

## Avvio rapido

```bash
dotnet user-secrets set "ConnectionStrings:Default" "Data Source=App_Data/partner.db" --project src/CP.Web
```

```bash
dotnet user-secrets set "Seed:Amministratore:Email" "tua-email@esempio.it" --project src/CP.Web
```

```bash
dotnet user-secrets set "Seed:Amministratore:Password" "una-password-di-almeno-12-caratteri-con-simbolo!" --project src/CP.Web
```

```bash
dotnet run --project src/CP.Web
```

Poi apri http://localhost:5310. Test:

```bash
dotnet test ConsulensPartner.sln
```

## Struttura

```
src/
  CP.Domain/          entità e regole di business, senza dipendenze esterne
  CP.Infrastructure/  database (EF Core: SQL Server, SQLite in locale), login (Identity), email
  CP.Web/             controller, viste Razor, servizi delle pagine, file statici
tests/
  CP.Tests/           test del dominio e dell'app web completa
docs/                 piano, inventari del vecchio portale, guida allo sviluppo
```

**Tecnologie previste**: come ConsulensHr. .NET 10, ASP.NET Core MVC con viste Razor, Entity Framework Core 10,
ASP.NET Identity, xUnit; grafica di ConsulensNew nella variante grigia (sfumature di grigio e bianco, pulsanti blu
scuro), con lo stesso criterio del tema beige di ConsulensHr. Per ora si lavora solo in locale su SQLite; la produzione sarà su
IIS con SQL Server, come ConsulensNew.

## Documentazione

| Documento | Contenuto |
|---|---|
| [docs/piano-migrazione.md](docs/piano-migrazione.md) | Perché si migra, com'è fatta la nuova app, mappa della piattaforma attuale, regole da conservare, cosa resta in PHP, dati, fasi, verifica delle commissioni, decisioni aperte. |
| [docs/inventario-portale.md](docs/inventario-portale.md) | Cosa fa oggi il portale Next.js: schermate, API, ruoli, regole di business, integrazioni, script, debito tecnico. |
| [docs/inventario-plugin-php.md](docs/inventario-plugin-php.md) | Cosa fanno oggi i due plugin WooCommerce, il protocollo con il portale, cosa può uscire da WordPress. |
| [docs/sviluppo.md](docs/sviluppo.md) | Avvio in locale, configurazione, accessi e permessi, test e regole del progetto, grafica e schema delle pagine. |
