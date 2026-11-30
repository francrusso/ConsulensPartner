# Negozio di prova (WooCommerce locale)

WordPress e WooCommerce in locale con WordPress Playground: girano in Node (PHP compilato in WebAssembly), senza
installare PHP. Serve solo a provare il portale senza PHP nostro (`docs/senza-php.md`); non è codice da pubblicare.

```bash
cd strumenti/negozio-prova && npm install
```

```bash
npm run crea
```

`crea` scarica WordPress e WooCommerce e prepara il negozio con `blueprint.json`: euro, IVA 22%, pagamento alla consegna,
i tre prodotti di prova Revolut (0 €), un piano annuale, l'apertura partita IVA e la dichiarazione dei redditi. Lo si fa una
volta sola; i dati restano in `dati/` (esclusa da git). Le volte dopo:

```bash
npm run avvia
```

Il negozio risponde su http://127.0.0.1:9400 (admin: `admin` / `password`, solo di prova).

- **Credenziali per il portale**: su HTTP WooCommerce non accetta le chiavi `ck_`/`cs_` in Basic auth, quindi in
  `dati/chiavi.json` c'è una *application password* di WordPress (ammessa su HTTP perché l'ambiente è dichiarato
  `local`): utente come `ChiaveConsumatore`, password come `SegretoConsumatore`.
- **Webhook**: WordPress non li consegna a indirizzi privati né a porte diverse da 80, 443 e 8080, ma 127.0.0.1 è lo
  stesso host del negozio e quel controllo salta: con il portale su `http://127.0.0.1:8080` la consegna funziona
  (`ASPNETCORE_URLS=http://127.0.0.1:8080`, `WooCommerce:IndirizzoWebhook=http://127.0.0.1:8080/api/webhooks/woocommerce`).
  WooCommerce consegna in background: qualche richiesta al negozio la fa partire.
- **WooCommerce Subscriptions** è a pagamento: per le prove sugli abbonamenti va installato a mano dallo .zip del proprio
  account WooCommerce.com.
- `npm run avvia` monta anche il plugin `wordpress/consulens-sconti-prodotto` (da attivare la prima volta: lo fa la verifica).
- `python3 verifica.py codice_revolut`, `coupon_e_webhook` e `sconto_per_prodotto` ripetono le verifiche della sotto-fase 10a.
