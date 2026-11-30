// Esegue i test del plugin consulens-sconti-prodotto con il PHP in WebAssembly del negozio di prova
// (strumenti/negozio-prova: npm install), senza PHP installato: node wordpress/test/esegui.mjs
// Prima controlla la sintassi del plugin con PHP 7.4 (il minimo dichiarato), poi esegue i test con PHP 8.3.
import { readFileSync, readdirSync } from "node:fs";
import { createRequire } from "node:module";
import { dirname, resolve } from "node:path";
import { fileURLToPath } from "node:url";

const radice = resolve(dirname(fileURLToPath(import.meta.url)), "..");
const require = createRequire(resolve(radice, "../strumenti/negozio-prova/package.json"));
const { PHP } = await import(require.resolve("@php-wasm/universal"));
const { loadNodeRuntime } = await import(require.resolve("@php-wasm/node"));
const plugin = readFileSync(resolve(radice, "consulens-sconti-prodotto/consulens-sconti-prodotto.php"));

async function conPhp(versione, lavoro) {
  const php = new PHP(await loadNodeRuntime(versione, { emscriptenOptions: { processId: process.pid } }));
  try {
    for (const cartella of ["/w", "/w/consulens-sconti-prodotto", "/w/test"]) php.mkdir(cartella);
    php.writeFile("/w/consulens-sconti-prodotto/consulens-sconti-prodotto.php", plugin);
    return await lavoro(php);
  } finally {
    php.exit();
  }
}

async function esegui(php, codice) {
  const r = await php.runStream({ code: codice });
  process.stdout.write(await r.stdoutText);
  process.stderr.write(await r.stderrText);
  return await r.exitCode;
}

let falliti = await conPhp("7.4", (php) => esegui(php,
  "<?php token_get_all(file_get_contents('/w/consulens-sconti-prodotto/consulens-sconti-prodotto.php'), TOKEN_PARSE); echo 'Sintassi PHP 7.4: ok' . PHP_EOL;"));
for (const test of readdirSync(resolve(radice, "test")).filter((f) => f.endsWith(".php"))) {
  falliti += await conPhp("8.3", (php) => {
    php.writeFile(`/w/test/${test}`, readFileSync(resolve(radice, "test", test)));
    return esegui(php, `<?php require '/w/test/${test}';`);
  });
}
process.exitCode = falliti ? 1 : 0;
