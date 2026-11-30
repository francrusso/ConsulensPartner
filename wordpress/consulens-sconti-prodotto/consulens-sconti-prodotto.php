<?php
/**
 * Plugin Name: Consulens Sconti per Prodotto
 * Description: Coupon di ConsulensPartner con sconti diversi per prodotto o variante, in un solo codice. È l'unico codice PHP di Consulens nel negozio: coupon, rinnovi, codici Revolut e webhook li gestisce il portale con le API di WooCommerce.
 * Version: 1.0.0
 * Requires at least: 6.5
 * Requires PHP: 7.4
 * Requires Plugins: woocommerce
 */
if (!defined('ABSPATH')) exit;

/**
 * Percentuali per prodotto o variante della prima annualità, dalla policy che il portale scrive sul coupon
 * (meta "_consulens_coupon_policy", schema 1, modo "product"). Null se il coupon non ha sconti per prodotto.
 * I rinnovi non passano da qui: il portale corregge gli abbonamenti con le API.
 */
function csp_percentuali($coupon) {
    $policy = $coupon->get_meta('_consulens_coupon_policy');
    if (is_string($policy)) $policy = json_decode($policy, true);
    if (!is_array($policy) || ($policy['version'] ?? null) !== 1 || ($policy['mode'] ?? null) !== 'product'
        || ($policy['discountType'] ?? null) !== 'percent' || !is_array($policy['initial']['products'] ?? null)) {
        return null;
    }
    $percentuali = [];
    foreach ($policy['initial']['products'] as $id => $valore) {
        if (preg_match('/^[1-9]\d*$/D', (string) $id) && is_numeric($valore) && $valore >= 0 && $valore <= 100) {
            $percentuali[(int) $id] = (float) $valore;
        }
    }
    return $percentuali;
}

/**
 * Sconto di una riga del carrello: la percentuale della variante, altrimenti quella del prodotto, applicata all'importo
 * che WooCommerce sta scontando (prezzo per quantità). Un prodotto senza percentuale non ha sconto.
 */
function csp_sconto($sconto, $importo, $riga, $singolo, $coupon) {
    $percentuali = csp_percentuali($coupon);
    if ($percentuali === null) return $sconto;
    $prodotto = is_array($riga) ? ($riga['data'] ?? null) : null;
    if (!$prodotto || !is_a($prodotto, 'WC_Product')) return 0;
    $variante = $prodotto->is_type('variation') ? (int) $prodotto->get_id() : 0;
    $padre = $variante ? (int) $prodotto->get_parent_id() : (int) $prodotto->get_id();
    $percentuale = $percentuali[$variante] ?? $percentuali[$padre] ?? 0.0;
    $base = (float) $importo;
    if (!is_finite($base) || $base <= 0) return 0;
    return min($base, max(0, round($base * $percentuale / 100, wc_get_rounding_precision())));
}

add_action('plugins_loaded', function () {
    // Finché è attivo il vecchio Consulens Portal Connector lo sconto lo calcola lui: niente doppioni.
    if (function_exists('consulens_portal_checkout_discount')) return;
    add_filter('woocommerce_coupon_get_discount_amount', 'csp_sconto', 30, 5);
}, 100);
