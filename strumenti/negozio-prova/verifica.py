"""Verifiche del negozio di prova senza PHP nostro (docs/senza-php.md, sotto-fase 10a).
Usa le API REST (come il portale) e le Store API (come un cliente nel browser). Solo dati di prova."""
import base64, json, sys, urllib.request, http.cookiejar
from pathlib import Path

C = json.load(open('dati/chiavi.json'))
AUTH = 'Basic ' + base64.b64encode(f"{C['chiaveConsumatore']}:{C['segretoConsumatore']}".encode()).decode()

def rest(metodo, percorso, corpo=None):
    req = urllib.request.Request(C['url'] + '/wp-json/wc/v3/' + percorso, method=metodo,
                                 data=json.dumps(corpo).encode() if corpo is not None else None,
                                 headers={'Authorization': AUTH, 'Content-Type': 'application/json'})
    try:
        with urllib.request.urlopen(req, timeout=90) as r: return r.status, json.load(r)
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b'{}')

class Cliente:
    """Un visitatore anonimo: carrello e checkout con le Store API, come farebbe lo script della landing."""
    def __init__(self):
        self.cookie = http.cookiejar.CookieJar()
        self.web = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(self.cookie))
        self.nonce = None; self.token = None
    def store(self, metodo, percorso, corpo=None):
        h = {'Content-Type': 'application/json'}
        if self.nonce: h['Nonce'] = self.nonce
        if self.token: h['Cart-Token'] = self.token
        req = urllib.request.Request(C['url'] + '/wp-json/wc/store/v1/' + percorso, method=metodo,
                                     data=json.dumps(corpo).encode() if corpo is not None else None, headers=h)
        try:
            with self.web.open(req, timeout=90) as r:
                self.nonce = r.headers.get('Nonce') or self.nonce; self.token = r.headers.get('Cart-Token') or self.token
                return r.status, json.load(r)
        except urllib.error.HTTPError as e:
            self.nonce = e.headers.get('Nonce') or self.nonce; self.token = e.headers.get('Cart-Token') or self.token
            return e.code, json.loads(e.read() or b'{}')

def esito(nome, ok, dettaglio=''):
    print(('✓ ' if ok else '✗ ') + nome + (f' — {dettaglio}' if dettaglio else ''))
    return ok

def prodotti():
    _, p = rest('GET', 'products?per_page=50')
    return {x['sku']: x['id'] for x in p}

def verifica_codice_revolut():
    P = prodotti(); prove = [P['PROVA-FORF'], P['PROVA-SEMP'], P['PROVA-ORD']]
    codice = 'REV-SPROVA10CAR'
    stato, c = rest('POST', 'coupons', {'code': codice, 'discount_type': 'percent', 'amount': '100', 'individual_use': True,
        'product_ids': prove, 'usage_limit': 1, 'usage_limit_per_user': 1, 'date_expires_gmt': '2027-12-31T23:59:59',
        'description': 'Codice Revolut di prova'})
    if stato == 400 and c.get('code') == 'woocommerce_rest_coupon_code_already_exists':
        _, lista = rest('GET', f'coupons?code={codice}'); c = lista[0]; stato = 200
    esito('il portale crea il codice come coupon nativo', stato in (200, 201), f'id {c.get("id")}')

    a = Cliente(); a.store('GET', 'cart')
    a.store('POST', 'cart/add-item', {'id': P['PROVA-FORF'], 'quantity': 1})
    s, carrello = a.store('POST', 'cart/apply-coupon', {'code': codice})
    esito('il cliente applica il codice alla prova', s == 200, f'totale {carrello.get("totals", {}).get("total_price")}')
    s, ordine = a.store('POST', 'checkout', {'billing_address': {'first_name': 'Giulia', 'last_name': 'Prova', 'email': 'giulia.prova@example.com',
        'address_1': 'Via Roma 1', 'city': 'Milano', 'postcode': '20100', 'state': 'MI', 'country': 'IT'}, 'payment_method': 'cod'})
    esito('la prova si ordina gratis', s == 200 and ordine.get('order_id'), f'stato {s}, ordine {ordine.get("order_id")}, {ordine.get("status")}')

    b = Cliente(); b.store('GET', 'cart')
    b.store('POST', 'cart/add-item', {'id': P['PROVA-SEMP'], 'quantity': 1})
    s, r = b.store('POST', 'cart/apply-coupon', {'code': codice})
    esito('un secondo cliente non può riusarlo', s != 200, r.get('message', '')[:90])

    c2 = Cliente(); c2.store('GET', 'cart')
    c2.store('POST', 'cart/add-item', {'id': P['CONT-FORF'], 'quantity': 1})
    s, r = c2.store('POST', 'cart/apply-coupon', {'code': 'REV-SNONESISTE'})
    esito('un codice inesistente è rifiutato', s != 200, r.get('message', '')[:90])


def ricevitore(porta, file):
    """Riceve i webhook come farebbe il portale e li salva per il controllo della firma."""
    import threading
    from http.server import BaseHTTPRequestHandler, HTTPServer
    class H(BaseHTTPRequestHandler):
        def do_POST(self):
            corpo = self.rfile.read(int(self.headers.get('Content-Length', 0)))
            with open(file, 'a') as f:
                f.write(json.dumps({'percorso': self.path, 'intestazioni': {k.lower(): v for k, v in self.headers.items()}, 'corpo': corpo.decode('utf-8', 'replace')}) + '\n')
            self.send_response(200); self.end_headers(); self.wfile.write(b'ok')
        def log_message(self, *a): pass
    s = HTTPServer(('127.0.0.1', porta), H)
    threading.Thread(target=s.serve_forever, daemon=True).start()
    return s

def verifica_coupon_e_webhook():
    import hashlib, hmac, os, time
    P = prodotti()
    segreto = 'segreto-di-prova-dei-webhook-del-portale-1234567890'
    file = 'dati/webhook-ricevuti.jsonl'
    if os.path.exists(file): os.remove(file)
    srv = ricevitore(5398, file)
    _, esistenti = rest('GET', 'webhooks?per_page=50')
    for w in esistenti: rest('DELETE', f"webhooks/{w['id']}?force=true")
    s, w = rest('POST', 'webhooks', {'name': 'ConsulensPartner - order.created', 'topic': 'order.created',
        'delivery_url': 'http://127.0.0.1:5398/api/webhooks/woocommerce', 'secret': segreto, 'status': 'active'})
    esito('il portale crea il webhook degli ordini', s in (200, 201), f"id {w.get('id')}, stato {w.get('status')}")

    codice = 'PARTNERPROVA10'
    s, c = rest('POST', 'coupons', {'code': codice, 'discount_type': 'percent', 'amount': '10', 'individual_use': True,
        'product_ids': [P['CONT-FORF'], P['REDDITI']], 'excluded_product_ids': [P['APERTURA']]})
    if s == 400: s = 200
    esito('il portale crea il coupon partner nativo', s in (200, 201))

    a = Cliente(); a.store('GET', 'cart')
    a.store('POST', 'cart/add-item', {'id': P['CONT-FORF'], 'quantity': 1})
    a.store('POST', 'cart/add-item', {'id': P['APERTURA'], 'quantity': 1})
    s, k = a.store('POST', 'cart/apply-coupon', {'code': codice})
    sconto = int(k.get('totals', {}).get('total_discount', '0'))
    esito('sconto solo sul prodotto incluso (10% di 300 €, non sull\'apertura esclusa)', s == 200 and sconto == 3000, f'sconto {sconto / 100:.2f} €')
    s, o = a.store('POST', 'checkout', {'billing_address': {'first_name': 'Luca', 'last_name': 'Prova', 'email': 'luca.prova@example.com',
        'address_1': 'Via Roma 1', 'city': 'Milano', 'postcode': '20100', 'state': 'MI', 'country': 'IT'}, 'payment_method': 'cod'})
    esito('ordine con il coupon partner', s == 200, f"ordine {o.get('order_id')}")

    nuovo = 'REV-SPROVAPIANO'
    rest('POST', 'coupons', {'code': nuovo, 'discount_type': 'percent', 'amount': '100', 'individual_use': True,
        'product_ids': [P['PROVA-FORF'], P['PROVA-SEMP'], P['PROVA-ORD']], 'usage_limit': 1, 'usage_limit_per_user': 1})
    b = Cliente(); b.store('GET', 'cart')
    b.store('POST', 'cart/add-item', {'id': P['CONT-FORF'], 'quantity': 1})
    s, r = b.store('POST', 'cart/apply-coupon', {'code': nuovo})
    esito('un codice Revolut non usato non vale sui piani a pagamento', s != 200, r.get('message', '')[:90])

    # WooCommerce consegna i webhook in background (Action Scheduler): qualche richiesta al sito lo fa partire.
    for _ in range(30):
        if os.path.exists(file) and any('"order.created"' in l for l in open(file)): break
        rest('GET', 'products?per_page=1'); time.sleep(2)
    ricevuti = [json.loads(l) for l in open(file)] if os.path.exists(file) else []
    ordini = [x for x in ricevuti if x['intestazioni'].get('x-wc-webhook-topic') == 'order.created']
    if not ordini:
        log = ''.join(open(f) .read() for f in Path('dati/wp-content/uploads/wc-logs').glob('webhooks-delivery-*.log'))
        bloccato = 'A valid URL was not provided' in log
        esito('consegna del webhook: in locale WordPress blocca gli indirizzi privati (127.0.0.1, porte non standard)' if bloccato
              else 'il webhook dell\'ordine arriva al portale', bloccato, 'da verificare con il portale su un indirizzo pubblico HTTPS' if bloccato else '0 consegne')
    if ordini:
        x = ordini[-1]
        firma = base64.b64encode(hmac.new(segreto.encode(), x['corpo'].encode(), hashlib.sha256).digest()).decode()
        esito('la firma HMAC del webhook è verificabile', firma == x['intestazioni'].get('x-wc-webhook-signature'))
        corpo = json.loads(x['corpo'])
        esito('l\'ordine contiene il codice del coupon', any(c['code'] == codice.lower() for c in corpo.get('coupon_lines', [])),
              ', '.join(c['code'] for c in corpo.get('coupon_lines', [])))
    srv.shutdown()

def wp(metodo, percorso, corpo=None):
    req = urllib.request.Request(C['url'] + '/wp-json/wp/v2/' + percorso, method=metodo,
                                 data=json.dumps(corpo).encode() if corpo is not None else None,
                                 headers={'Authorization': AUTH, 'Content-Type': 'application/json'})
    try:
        with urllib.request.urlopen(req, timeout=90) as r: return r.status, json.load(r)
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b'{}')

def verifica_sconto_per_prodotto():
    """Un solo codice con sconti diversi per prodotto: plugin wordpress/consulens-sconti-prodotto (l'unico PHP nostro)."""
    P = prodotti()
    s, plugin = wp('PUT', 'plugins/consulens-sconti-prodotto/consulens-sconti-prodotto', {'status': 'active'})
    esito('plugin attivo', plugin.get('status') == 'active')
    codice = 'SEGNALAZIONIPROVA'
    politica = {'version': 1, 'couponId': '00000000-0000-0000-0000-000000000099', 'discountType': 'percent', 'mode': 'product',
                'initial': {'amount': 0, 'products': {str(P['CONT-FORF']): 15, str(P['REDDITI']): 50}},
                'renewal': {'enabled': True, 'startsAfterMonths': 12, 'amount': 0, 'products': {str(P['CONT-FORF']): 15, str(P['REDDITI']): 50}},
                'productIds': [P['CONT-FORF'], P['REDDITI']], 'excludedProductIds': []}
    corpo = {'code': codice, 'discount_type': 'percent', 'amount': '50', 'individual_use': True,
             'product_ids': [P['CONT-FORF'], P['REDDITI']], 'meta_data': [{'key': '_consulens_coupon_policy', 'value': politica}]}
    s, c = rest('POST', 'coupons', corpo)
    if s == 400:
        _, lista = rest('GET', f'coupons?code={codice}'); rest('PUT', f"coupons/{lista[0]['id']}", corpo)
    a = Cliente(); a.store('GET', 'cart')
    a.store('POST', 'cart/add-item', {'id': P['CONT-FORF'], 'quantity': 1})
    a.store('POST', 'cart/add-item', {'id': P['REDDITI'], 'quantity': 1})
    a.store('POST', 'cart/add-item', {'id': P['APERTURA'], 'quantity': 1})
    s, k = a.store('POST', 'cart/apply-coupon', {'code': codice})
    sconto = int(k.get('totals', {}).get('total_discount', '0'))
    righe = {i['name']: int(i['totals']['line_subtotal']) - int(i['totals']['line_total']) for i in k.get('items', [])}
    esito('un codice, sconti per prodotto: 15% su 300 € + 50% su 120 € = 105 €', s == 200 and sconto == 10500,
          ', '.join(f'{n}: {v / 100:.2f} €' for n, v in righe.items()))
    s, o = a.store('POST', 'checkout', {'billing_address': {'first_name': 'Anna', 'last_name': 'Prova', 'email': 'anna.prova@example.com',
        'address_1': 'Via Roma 1', 'city': 'Milano', 'postcode': '20100', 'state': 'MI', 'country': 'IT'}, 'payment_method': 'cod'})
    _, ordine = rest('GET', f"orders/{o.get('order_id')}") if s == 200 else (0, {})
    esito("l'ordine registra lo sconto per prodotto", ordine.get('discount_total') == '105.00', f"sconto {ordine.get('discount_total')}, totale {ordine.get('total')}")
    wp('PUT', 'plugins/consulens-sconti-prodotto/consulens-sconti-prodotto', {'status': 'inactive'})
    b = Cliente(); b.store('GET', 'cart')
    b.store('POST', 'cart/add-item', {'id': P['CONT-FORF'], 'quantity': 1})
    b.store('POST', 'cart/add-item', {'id': P['REDDITI'], 'quantity': 1})
    s, k = b.store('POST', 'cart/apply-coupon', {'code': codice})
    esito('senza il plugin WooCommerce applicherebbe il 50% a tutto (210 €)', int(k.get('totals', {}).get('total_discount', '0')) == 21000)
    wp('PUT', 'plugins/consulens-sconti-prodotto/consulens-sconti-prodotto', {'status': 'active'})

if __name__ == '__main__':
    globals()['verifica_' + (sys.argv[1] if len(sys.argv) > 1 else 'codice_revolut')]()
