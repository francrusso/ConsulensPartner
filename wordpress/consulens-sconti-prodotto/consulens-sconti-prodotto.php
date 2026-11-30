<?php
/**
 * Plugin Name: Consulens Sconti per Prodotto
 * Description: Coupon di ConsulensPartner in un solo codice: sconti diversi per prodotto o variante e, sugli abbonamenti, lo sconto della prima annualità su tutti i pagamenti del primo anno e quello dei rinnovi dopo. È l'unico codice PHP di Consulens nel negozio: il resto lo gestisce il portale con le API di WooCommerce.
 * Version: 1.1.0
 * Requires at least: 6.5
 * Requires PHP: 7.4
 * Requires Plugins: woocommerce
 */
if (!defined('ABSPATH')) exit;

/** La policy che il portale scrive sul coupon (meta "_consulens_coupon_policy", schema 1), o null se il coupon non è del portale. */
function csp_policy($coupon) {
    if (!is_a($coupon, 'WC_Coupon')) return null;
    $p = $coupon->get_meta('_consulens_coupon_policy');
    if (is_string($p)) $p = json_decode($p, true);
    if (!is_array($p) || ($p['version'] ?? null) !== 1 || !in_array($p['mode'] ?? null, ['product', 'global'], true)
        || !in_array($p['discountType'] ?? null, ['percent', 'fixed'], true) || !is_array($p['initial'] ?? null)) return null;
    return $p;
}

/** Prima annualità o rinnovi: la fase dei rinnovi parte "startsAfterMonths" mesi (12) dopo l'inizio dell'abbonamento. */
function csp_fase($policy, $inizio, $periodo) {
    $mesi = max(1, (int) ($policy['renewal']['startsAfterMonths'] ?? 12));
    return $inizio && $periodo && $periodo >= wcs_add_months($inizio, $mesi) ? 'renewal' : 'initial';
}

/** Il prodotto rientra nel coupon: tra gli inclusi (se ce ne sono) e non tra gli esclusi. */
function csp_incluso($policy, $prodotto, $variante) {
    $ids = array_filter([(int) $prodotto, (int) $variante]);
    $inclusi = array_map('intval', (array) ($policy['productIds'] ?? []));
    $esclusi = array_map('intval', (array) ($policy['excludedProductIds'] ?? []));
    return (!$inclusi || array_intersect($ids, $inclusi)) && !array_intersect($ids, $esclusi);
}

/** Lo sconto della fase: la percentuale del prodotto (prima la variante) nel modo "product", altrimenti l'importo unico. */
function csp_valore($policy, $fase, $prodotto, $variante) {
    $f = $fase === 'renewal' ? ($policy['renewal'] ?? []) : $policy['initial'];
    if (($fase === 'renewal' && empty($f['enabled'])) || !csp_incluso($policy, $prodotto, $variante)) return 0.0;
    if ($policy['mode'] === 'global') return max(0.0, (float) ($f['amount'] ?? 0));
    $prodotti = is_array($f['products'] ?? null) ? $f['products'] : [];
    foreach ([(int) $variante, (int) $prodotto] as $id) {
        if ($id && isset($prodotti[$id])) return max(0.0, min(100.0, (float) $prodotti[$id]));
    }
    return 0.0;
}

/** La fase di un ordine di rinnovo (dal periodo annotato) o di un abbonamento (dalla prossima scadenza). */
function csp_fase_documento($policy, $doc) {
    if (!$doc || !function_exists('wcs_is_subscription')) return 'initial';
    if (wcs_is_subscription($doc)) return csp_fase($policy, (int) $doc->get_time('start'), (int) $doc->get_time('next_payment'));
    if (!wcs_order_contains_renewal($doc)) return 'initial';
    $abbonamenti = wcs_get_subscriptions_for_renewal_order($doc);
    $abbonamento = reset($abbonamenti);
    $creato = $doc->get_date_created();
    $periodo = strtotime((string) $doc->get_meta('_consulens_period_at')) ?: ($creato ? $creato->getTimestamp() : 0);
    return $abbonamento ? csp_fase($policy, (int) $abbonamento->get_time('start'), $periodo) : 'initial';
}

/**
 * Sconto di una riga quando WooCommerce lo calcola: carrello, pagamenti ricorrenti del carrello (prima annualità) o
 * ricalcolo di un ordine o abbonamento. Nel modo "product" la percentuale del prodotto; nel modo unico lo calcola
 * WooCommerce, tranne su ordini e abbonamenti già nella fase dei rinnovi.
 */
function csp_sconto($sconto, $importo, $riga, $singolo, $coupon) {
    $policy = csp_policy($coupon);
    if (!$policy || $policy['discountType'] !== 'percent') return $sconto;
    $fase = 'initial';
    if (is_array($riga)) $prodotto = $riga['data'] ?? null;
    elseif (is_a($riga, 'WC_Order_Item_Product')) { $prodotto = $riga->get_product(); $fase = csp_fase_documento($policy, $riga->get_order()); }
    else return $sconto;
    if ($policy['mode'] === 'global' && $fase === 'initial') return $sconto;
    if (!$prodotto || !is_a($prodotto, 'WC_Product')) return $policy['mode'] === 'product' ? 0 : $sconto;
    $variante = $prodotto->is_type('variation') ? (int) $prodotto->get_id() : 0;
    $padre = $variante ? (int) $prodotto->get_parent_id() : (int) $prodotto->get_id();
    $base = (float) $importo;
    if (!is_finite($base) || $base <= 0) return 0;
    return min($base, max(0, round($base * csp_valore($policy, $fase, $padre, $variante) / 100, wc_get_rounding_precision())));
}

/**
 * Riscrive lo sconto del coupon partner su un ordine di rinnovo o un abbonamento, per la fase data: righe dal prezzo
 * pieno meno lo sconto della fase, poi tasse e totali. Solo se è l'unico coupon: con altri coupon resta com'è.
 */
function csp_applica($doc, $fase) {
    $voci = $doc->get_items('coupon');
    $voce = count($voci) === 1 ? reset($voci) : null;
    $policy = $voce ? csp_policy(new WC_Coupon($voce->get_code())) : null;
    if (!$policy) {
        if (count($voci) > 1) csp_log(sprintf('Documento %d con più coupon: sconto dei rinnovi non ricalcolato.', $doc->get_id()));
        return false;
    }
    $righe = $doc->get_items('line_item');
    $quota = null;
    if ($policy['discountType'] === 'fixed') {
        $idonee = array_filter($righe, function ($r) use ($policy) { return csp_incluso($policy, $r->get_product_id(), $r->get_variation_id()); });
        $totale = array_sum(array_map(function ($r) { return (float) $r->get_subtotal(); }, $idonee));
        $f = $fase === 'renewal' ? ($policy['renewal'] ?? []) : $policy['initial'];
        $importo = $fase === 'renewal' && empty($f['enabled']) ? 0.0 : max(0.0, (float) ($f['amount'] ?? 0));
        $quota = $totale > 0 ? min($importo, $totale) / $totale * 100 : 0;
    }
    $precisione = wc_get_rounding_precision();
    $somma = 0.0;
    foreach ($righe as $id => $r) {
        $base = (float) $r->get_subtotal();
        $pct = $quota === null ? csp_valore($policy, $fase, $r->get_product_id(), $r->get_variation_id()) : (isset($idonee[$id]) ? $quota : 0);
        $sconto = min($base, max(0, round($base * $pct / 100, $precisione)));
        $r->set_total($base - $sconto);
        $somma += $sconto;
    }
    $doc->calculate_totals(true);
    $tasse = 0.0;
    foreach ($righe as $r) $tasse += (float) $r->get_subtotal_tax() - (float) $r->get_total_tax();
    $voce->set_discount(round($somma, $precisione));
    $voce->set_discount_tax(max(0, round($tasse, $precisione)));
    $voce->save();
    $doc->save();
    return true;
}

/**
 * Un rinnovo appena creato da Subscriptions: si annota il periodo pagato (la scadenza in programma, prima che
 * Subscriptions la sposti: il portale la usa per le commissioni) e lo sconto del coupon partner segue la fase. Dopo
 * l'anniversario anche l'abbonamento passa ai prezzi dei rinnovi.
 */
function csp_rinnovo($ordine, $abbonamento) {
    try {
        if (!is_a($ordine, 'WC_Order') || !is_a($abbonamento, 'WC_Subscription')) return $ordine;
        $periodo = (int) $abbonamento->get_time('next_payment') ?: time();
        if (!$ordine->get_meta('_consulens_period_at')) {
            $ordine->update_meta_data('_consulens_period_at', gmdate('Y-m-d\TH:i:s\Z', $periodo));
            $ordine->save();
        }
        foreach ($ordine->get_items('coupon') as $voce) {
            $policy = csp_policy(new WC_Coupon($voce->get_code()));
            if (!$policy) continue;
            $fase = csp_fase($policy, (int) $abbonamento->get_time('start'), $periodo);
            if (csp_applica($ordine, $fase) && $fase === 'renewal') csp_applica($abbonamento, $fase);
            break;
        }
    } catch (Throwable $e) {
        csp_log(sprintf('Rinnovo %d: sconto non ricalcolato (%s).', is_object($ordine) ? $ordine->get_id() : 0, $e->getMessage()));
    }
    return $ordine;
}

function csp_log($messaggio) {
    if (function_exists('wc_get_logger')) wc_get_logger()->warning($messaggio, ['source' => 'consulens-sconti-prodotto']);
}

add_action('plugins_loaded', function () {
    // Finché è attivo il vecchio Consulens Portal Connector sconti e rinnovi li gestisce lui: niente doppioni.
    if (function_exists('consulens_portal_checkout_discount')) return;
    add_filter('woocommerce_coupon_get_discount_amount', 'csp_sconto', 30, 5);
    // Subscriptions toglie dai pagamenti ricorrenti i coupon non "ricorrenti": il coupon partner resta, con lo sconto della prima annualità.
    add_filter('wcs_bypass_coupon_removal', function ($salta, $coupon, $tipo, $calcolo) {
        return $salta || ($calcolo === 'recurring_total' && csp_policy($coupon) !== null);
    }, 20, 4);
    // ...e non lo rifiuta quando si ricalcola un abbonamento ("solo coupon ricorrenti sugli abbonamenti").
    add_filter('woocommerce_subscriptions_validate_coupon_type', function ($valida, $coupon) {
        return $valida && csp_policy($coupon) === null;
    }, 20, 2);
    add_filter('wcs_renewal_order_created', 'csp_rinnovo', 30, 2);
}, 100);
