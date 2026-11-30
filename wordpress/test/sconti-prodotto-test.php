<?php
// Test del plugin consulens-sconti-prodotto con un WooCommerce e un Subscriptions finti (solo ciò che il plugin usa).
// Si lancia con: node wordpress/test/esegui.mjs
define('ABSPATH', '/');
$GLOBALS['hooks'] = [];
$GLOBALS['log'] = [];
$GLOBALS['coupon'] = [];
function add_filter($nome, $cb, $priorita = 10, $argomenti = 1) { $GLOBALS['hooks'][$nome][] = $cb; }
function add_action($nome, $cb, $priorita = 10, $argomenti = 1) { $GLOBALS['hooks'][$nome][] = $cb; }
function hook($nome, ...$argomenti) { return call_user_func_array($GLOBALS['hooks'][$nome][0], $argomenti); }
function wc_get_rounding_precision() { return 4; }
function wc_get_logger() { return new class { public function warning($m, $c) { $GLOBALS['log'][] = $m; } }; }
function wcs_add_months($ts, $mesi) { $d = (new DateTime('@' . $ts))->modify("+$mesi months"); return $d->getTimestamp(); }
function wcs_is_subscription($d) { return $d instanceof WC_Subscription; }
function wcs_order_contains_renewal($o) { return !empty($o->rinnovo_di); }
function wcs_get_subscriptions_for_renewal_order($o) { return [$o->rinnovo_di]; }

class WC_Coupon {
    private $codice;
    public function __construct($codice) { $this->codice = $codice; }
    public function get_code() { return $this->codice; }
    public function get_meta($chiave) { return $chiave === '_consulens_coupon_policy' ? ($GLOBALS['coupon'][$this->codice] ?? '') : ''; }
}
class WC_Product {
    public function __construct(public $id, public $padre = 0) {}
    public function get_id() { return $this->id; }
    public function get_parent_id() { return $this->padre; }
    public function is_type($t) { return $t === 'variation' && $this->padre > 0; }
}
class WC_Order_Item_Product {
    public $total, $ordine;
    public function __construct(public $prodotto, public $variante, public $subtotal) { $this->total = $subtotal; }
    public function get_product() { return new WC_Product($this->variante ?: $this->prodotto, $this->variante ? $this->prodotto : 0); }
    public function get_product_id() { return $this->prodotto; }
    public function get_variation_id() { return $this->variante; }
    public function get_order() { return $this->ordine; }
    public function get_subtotal() { return $this->subtotal; }
    public function get_total() { return $this->total; }
    public function set_total($v) { $this->total = $v; }
    public function get_subtotal_tax() { return round($this->subtotal * 0.22, 2); }
    public function get_total_tax() { return round($this->total * 0.22, 2); }
}
class WC_Order_Item_Coupon {
    public $discount = 0, $discount_tax = 0;
    public function __construct(public $code) {}
    public function get_code() { return $this->code; }
    public function set_discount($v) { $this->discount = $v; }
    public function set_discount_tax($v) { $this->discount_tax = $v; }
    public function save() {}
}
class WC_Order {
    public $meta = [], $totale = 0, $rinnovo_di = null, $salvato = 0;
    public function __construct(public $id, public $righe, public $coupon) { foreach ($righe as $r) $r->ordine = $this; }
    public function get_id() { return $this->id; }
    public function get_items($tipo = 'line_item') { return $tipo === 'coupon' ? $this->coupon : $this->righe; }
    public function get_meta($k) { return $this->meta[$k] ?? ''; }
    public function update_meta_data($k, $v) { $this->meta[$k] = $v; }
    public function get_date_created() { return null; }
    public function calculate_totals($tasse) { $this->totale = array_sum(array_map(fn($r) => $r->total + $r->get_total_tax(), $this->righe)); }
    public function save() { $this->salvato++; }
}
class WC_Subscription extends WC_Order {
    public $tempi = [];
    public function get_time($k) { return $this->tempi[$k] ?? 0; }
}

require __DIR__ . '/../consulens-sconti-prodotto/consulens-sconti-prodotto.php';
hook('plugins_loaded');

$falliti = 0;
function verifica($nome, $atteso, $ottenuto) {
    global $falliti;
    $ok = $atteso === $ottenuto;
    if (!$ok) $falliti++;
    echo ($ok ? '✓ ' : '✗ ') . $nome . ($ok ? '' : ' — atteso ' . var_export($atteso, true) . ', ottenuto ' . var_export($ottenuto, true)) . PHP_EOL;
}
function politica($modo, $tipo, $iniziale, $rinnovi, $prodottiIniziali = [], $prodottiRinnovi = [], $inclusi = []) {
    return ['version' => 1, 'couponId' => 'x', 'discountType' => $tipo, 'mode' => $modo,
        'initial' => ['amount' => $iniziale, 'products' => $prodottiIniziali],
        'renewal' => ['enabled' => $rinnovi !== null, 'startsAfterMonths' => 12, 'amount' => $rinnovi ?? 0, 'products' => $prodottiRinnovi],
        'productIds' => $inclusi, 'excludedProductIds' => []];
}
$t = fn($s) => (new DateTime($s, new DateTimeZone('UTC')))->getTimestamp();

$GLOBALS['coupon']['segnalazioni'] = json_encode(politica('product', 'percent', 0, 0, ['10' => 15, '11' => 50], ['10' => 10, '11' => 20], [10, 11]));
$GLOBALS['coupon']['rossi10'] = politica('global', 'percent', 10, null);
$GLOBALS['coupon']['verdi10'] = politica('global', 'percent', 10, 5);
$GLOBALS['coupon']['bianchi20'] = politica('global', 'fixed', 20, null);
$segnalazioni = new WC_Coupon('segnalazioni');

// Checkout: come prima, una percentuale per prodotto; nel modo unico decide WooCommerce.
verifica('carrello: 15% sul prodotto 10', 45.0, csp_sconto(999, 300, ['data' => new WC_Product(10)], true, $segnalazioni));
verifica('carrello: 50% sulla variante del prodotto 11', 60.0, csp_sconto(999, 120, ['data' => new WC_Product(111, 11)], true, $segnalazioni));
verifica('carrello: un prodotto fuori dalla policy non ha sconto', 0, csp_sconto(999, 80, ['data' => new WC_Product(12)], true, $segnalazioni) * 1);
verifica('carrello: sconto unico calcolato da WooCommerce', 3.0, csp_sconto(3.0, 30, ['data' => new WC_Product(10)], true, new WC_Coupon('rossi10')));
verifica('un coupon senza policy non si tocca', 7.0, csp_sconto(7.0, 30, ['data' => new WC_Product(10)], true, new WC_Coupon('natale')));

// Pagamenti ricorrenti: il coupon partner resta (sconto della prima annualità), gli altri come decide Subscriptions.
verifica('il coupon partner resta nei pagamenti ricorrenti', true, hook('wcs_bypass_coupon_removal', false, new WC_Coupon('rossi10'), 'percent', 'recurring_total'));
verifica('un coupon qualunque esce dai pagamenti ricorrenti', false, hook('wcs_bypass_coupon_removal', false, new WC_Coupon('natale'), 'percent', 'recurring_total'));
verifica('Subscriptions non rifiuta il coupon partner su un abbonamento', false, hook('woocommerce_subscriptions_validate_coupon_type', true, new WC_Coupon('rossi10'), true));
verifica('...e controlla gli altri', true, hook('woocommerce_subscriptions_validate_coupon_type', true, new WC_Coupon('natale'), true));

// Rinnovi di un abbonamento mensile iniziato il 15/01/2026 alle 10.
function abbonamento($codice, $righe, $prossimo) {
    $a = new WC_Subscription(700, $righe, [new WC_Order_Item_Coupon($codice)]);
    $a->tempi = ['start' => (new DateTime('2026-01-15 10:00:00', new DateTimeZone('UTC')))->getTimestamp(),
        'next_payment' => (new DateTime($prossimo, new DateTimeZone('UTC')))->getTimestamp()];
    return $a;
}
function rinnovo($codice, $righe, $prossimo) {
    $a = abbonamento($codice, array_map(fn($r) => clone $r, $righe), $prossimo);
    $o = new WC_Order(900, $righe, [new WC_Order_Item_Coupon($codice)]);
    $o->rinnovo_di = $a;
    hook('wcs_renewal_order_created', $o, $a);
    return [$o, $a];
}

[$o, $a] = rinnovo('rossi10', [new WC_Order_Item_Product(10, 0, 30.0)], '2026-12-15 10:00:00');
verifica('12° pagamento (15/12/2026): prima annualità, 27 €', 27.0, $o->righe[0]->total);
verifica('il periodo pagato si annota sul rinnovo', '2026-12-15T10:00:00Z', $o->meta['_consulens_period_at']);
verifica('lo sconto del coupon è 3 € più IVA', [3.0, 0.66], [$o->coupon[0]->discount, $o->coupon[0]->discount_tax]);
verifica("prima dell'anniversario l'abbonamento non cambia", 30.0, $a->righe[0]->total);

[$o, $a] = rinnovo('rossi10', [new WC_Order_Item_Product(10, 0, 30.0)], '2027-01-15 10:00:00');
verifica('13° pagamento (anniversario), solo primo anno: 30 €', 30.0, $o->righe[0]->total);
verifica("dall'anniversario anche l'abbonamento torna a 30 €", 30.0, $a->righe[0]->total);

[$o] = rinnovo('verdi10', [new WC_Order_Item_Product(10, 0, 30.0)], '2027-02-15 10:00:00');
verifica('rinnovo con sconto dei rinnovi al 5%: 28,50 €', 28.5, $o->righe[0]->total);

[$o] = rinnovo('segnalazioni', [new WC_Order_Item_Product(10, 0, 300.0), new WC_Order_Item_Product(11, 111, 120.0), new WC_Order_Item_Product(12, 0, 80.0)], '2027-01-15 10:00:00');
verifica('rinnovo per prodotto: 10% e 20%, nulla fuori policy', [270.0, 96.0, 80.0], array_map(fn($r) => $r->total, $o->righe));
[$o] = rinnovo('segnalazioni', [new WC_Order_Item_Product(10, 0, 300.0), new WC_Order_Item_Product(11, 111, 120.0)], '2026-06-15 10:00:00');
verifica('nel primo anno per prodotto: 15% e 50%', [255.0, 60.0], array_map(fn($r) => $r->total, $o->righe));

[$o] = rinnovo('bianchi20', [new WC_Order_Item_Product(10, 0, 30.0), new WC_Order_Item_Product(11, 0, 70.0)], '2026-03-15 10:00:00');
verifica('importo fisso di 20 € diviso sulle righe', [24.0, 56.0], array_map(fn($r) => $r->total, $o->righe));

$o = new WC_Order(901, [new WC_Order_Item_Product(10, 0, 30.0)], [new WC_Order_Item_Coupon('rossi10'), new WC_Order_Item_Coupon('altro')]);
$o->rinnovo_di = abbonamento('rossi10', [], '2027-01-15 10:00:00');
hook('wcs_renewal_order_created', $o, $o->rinnovo_di);
verifica('con più coupon il rinnovo resta com\'è e si annota nel log', [30.0, 1], [$o->righe[0]->total, count($GLOBALS['log'])]);

// Ricalcolo di un ordine di rinnovo in amministrazione dopo l'anniversario: sconto dei rinnovi.
[$o] = rinnovo('verdi10', [new WC_Order_Item_Product(10, 0, 30.0)], '2027-02-15 10:00:00');
verifica('ricalcolo di un rinnovo dopo l\'anniversario: 5%', 1.5, csp_sconto(3.0, 30, $o->righe[0], true, new WC_Coupon('verdi10')));

exit($falliti ? 1 : 0);
