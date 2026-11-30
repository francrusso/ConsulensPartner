# Codice di Consulens nel negozio WordPress

Un solo plugin, deciso il 30/11/2026 (`docs/senza-php.md`): tutto il resto lo fa ConsulensPartner con le API di
WooCommerce.

## `consulens-sconti-prodotto`

Un coupon con sconti diversi per prodotto o variante in **un solo codice**, che i coupon nativi di WooCommerce non
permettono. Legge la policy che il portale scrive sul coupon (meta `_consulens_coupon_policy`, schema 1, modo
`product`) e, al checkout, sconta ogni riga con la percentuale del suo prodotto o della sua variante; un prodotto senza
percentuale non ha sconto. Il coupon nativo deve avere i prodotti della policy tra quelli inclusi e come importo la
percentuale più alta. I rinnovi non passano da qui: il portale corregge gli abbonamenti via API.

Finché è attivo il vecchio Consulens Portal Connector il plugin non fa nulla, per non scontare due volte.

Prova nel negozio locale (`strumenti/negozio-prova`, dove è già montato): `python3 verifica.py sconto_per_prodotto`.
Per installarlo nel negozio vero: comprimere la cartella `consulens-sconti-prodotto` in uno .zip e caricarlo da
Plugin → Aggiungi nuovo → Carica plugin.
