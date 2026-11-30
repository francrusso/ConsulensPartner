<?php
// Finché il vecchio Consulens Portal Connector è attivo il plugin non aggancia nulla (niente sconti doppi).
define('ABSPATH', '/');
$GLOBALS['hooks'] = [];
function add_filter($nome, $cb, $priorita = 10, $argomenti = 1) { $GLOBALS['hooks'][$nome][] = $cb; }
function add_action($nome, $cb, $priorita = 10, $argomenti = 1) { $GLOBALS['hooks'][$nome][] = $cb; }
function consulens_portal_checkout_discount() {}
require __DIR__ . '/../consulens-sconti-prodotto/consulens-sconti-prodotto.php';
call_user_func($GLOBALS['hooks']['plugins_loaded'][0]);
$ok = array_keys($GLOBALS['hooks']) === ['plugins_loaded'];
echo ($ok ? '✓ ' : '✗ ') . 'con il connettore attivo il plugin non aggancia nulla' . PHP_EOL;
exit($ok ? 0 : 1);
