// Esportazione del vecchio portale in file CSV, senza psql: usa il driver "postgres" già installato nel vecchio portale.
//
// Uso, dalla cartella del vecchio portale (quella con node_modules e .env.local):
//   node --env-file=.env.local /percorso/strumenti/esporta-portale/esporta.mjs /percorso/della/cartella-di-uscita
//
// Fa le stesse cose di esporta.sql: solo letture, una transazione READ ONLY con una sola fotografia (REPEATABLE READ),
// COPY … TO STDOUT in CSV con intestazione, date in UTC, e il file conteggi.csv con le righe per tabella.
// I file contengono dati personali, hash delle password e codici Revolut in chiaro: vanno cancellati dopo l'importazione.

import { createRequire } from "node:module";
import { mkdir, writeFile } from "node:fs/promises";
import { createWriteStream } from "node:fs";
import { pipeline } from "node:stream/promises";
import path from "node:path";

export const TABELLE = [
  ["collaborators", "created_at, id"],
  ["users", "created_at, id"],
  ["payout_rules", "created_at, id"],
  ["contracts", "created_at, id"],
  ["coupons", "created_at, id"],
  ["coupon_collaborators", "created_at, id"],
  ["coupon_platform_links", "created_at, id"],
  ["sales", "created_at, id"],
  ["commissions", "created_at, id"],
  ["leads", "created_at, id"],
  ["materials", "created_at, id"],
  ["partner_campaigns", "created_at, id"],
  ["partner_code_deliveries", "created_at, id"],
  ["partner_code_batches", "created_at, id"],
  ["partner_campaign_codes", "created_at, id"],
  ["partner_campaign_operations", "created_at, id"],
  ["private_files", "created_at, key"],
  ["audit_logs", "created_at, id"],
];

async function main() {
  const uscita = process.argv[2];
  if (!uscita) throw new Error("Indica la cartella di uscita: node esporta.mjs <cartella>");
  if (!process.env.DATABASE_URL) throw new Error("DATABASE_URL non impostata (usa --env-file=.env.local).");
  const postgres = createRequire(path.join(process.cwd(), "package.json"))("postgres");
  const ssl = process.env.DATABASE_SSL?.trim().toLowerCase() === "require" ? "require" : false;
  const sql = postgres(process.env.DATABASE_URL, { max: 1, prepare: false, ssl, connect_timeout: 15 });
  await mkdir(uscita, { recursive: true });
  try {
    await sql.begin("isolation level repeatable read read only", async (tx) => {
      await tx.unsafe("set local time zone 'UTC'");
      await tx.unsafe("set local datestyle to iso, ymd");
      await tx.unsafe("set local extra_float_digits to 3");
      const conteggi = [];
      for (const [tabella, ordine] of TABELLE) {
        const copia = await tx.unsafe(`copy (select * from ${tabella} order by ${ordine}) to stdout with (format csv, header)`).readable();
        await pipeline(copia, createWriteStream(path.join(uscita, `${tabella}.csv`)));
        const [{ righe }] = await tx.unsafe(`select count(*)::int as righe from ${tabella}`);
        conteggi.push(`${tabella},${righe}`);
        console.log(`${tabella}: ${righe} righe`);
      }
      await writeFile(path.join(uscita, "conteggi.csv"), ["tabella,righe", ...conteggi, ""].join("\n"));
    });
  } finally {
    await sql.end({ timeout: 5 });
  }
  console.log(`Esportazione completata in ${uscita}.`);
}

main().catch((errore) => {
  console.error(errore instanceof Error ? errore.message : errore);
  process.exit(1);
});
