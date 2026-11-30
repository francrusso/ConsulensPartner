-- Esportazione del vecchio portale (PostgreSQL) in file CSV, per l'importazione in ConsulensPartner.
--
-- Uso, dalla cartella in cui scrivere i file:
--   psql "$DATABASE_URL" -f /percorso/strumenti/esporta-portale/esporta.sql
--
-- Solo letture, in una transazione READ ONLY con una sola fotografia del database (REPEATABLE READ): le tabelle sono
-- coerenti tra loro anche se il portale è acceso. Date in UTC e in formato ISO; nessuna conversione: le fa l'importazione.
-- I file contengono dati personali, hash delle password e codici Revolut in chiaro: vanno cancellati dopo l'importazione.

\set ON_ERROR_STOP on
SET TIME ZONE 'UTC';
SET DateStyle TO ISO, YMD;
SET IntervalStyle TO iso_8601;
SET extra_float_digits TO 3;
BEGIN ISOLATION LEVEL REPEATABLE READ READ ONLY;

\copy (SELECT * FROM collaborators ORDER BY created_at, id) TO 'collaborators.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM users ORDER BY created_at, id) TO 'users.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM payout_rules ORDER BY created_at, id) TO 'payout_rules.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM contracts ORDER BY created_at, id) TO 'contracts.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM coupons ORDER BY created_at, id) TO 'coupons.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM coupon_collaborators ORDER BY created_at, id) TO 'coupon_collaborators.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM coupon_platform_links ORDER BY created_at, id) TO 'coupon_platform_links.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM sales ORDER BY created_at, id) TO 'sales.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM commissions ORDER BY created_at, id) TO 'commissions.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM leads ORDER BY created_at, id) TO 'leads.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM materials ORDER BY created_at, id) TO 'materials.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM partner_campaigns ORDER BY created_at, id) TO 'partner_campaigns.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM partner_code_deliveries ORDER BY created_at, id) TO 'partner_code_deliveries.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM partner_code_batches ORDER BY created_at, id) TO 'partner_code_batches.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM partner_campaign_codes ORDER BY created_at, id) TO 'partner_campaign_codes.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM partner_campaign_operations ORDER BY created_at, id) TO 'partner_campaign_operations.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM private_files ORDER BY created_at, key) TO 'private_files.csv' WITH (FORMAT csv, HEADER)
\copy (SELECT * FROM audit_logs ORDER BY created_at, id) TO 'audit_logs.csv' WITH (FORMAT csv, HEADER)

-- Righe per tabella nella stessa fotografia: l'importazione controlla di averle lette tutte.
\copy (SELECT 'collaborators' AS tabella, count(*) AS righe FROM collaborators UNION ALL SELECT 'users', count(*) FROM users UNION ALL SELECT 'payout_rules', count(*) FROM payout_rules UNION ALL SELECT 'contracts', count(*) FROM contracts UNION ALL SELECT 'coupons', count(*) FROM coupons UNION ALL SELECT 'coupon_collaborators', count(*) FROM coupon_collaborators UNION ALL SELECT 'coupon_platform_links', count(*) FROM coupon_platform_links UNION ALL SELECT 'sales', count(*) FROM sales UNION ALL SELECT 'commissions', count(*) FROM commissions UNION ALL SELECT 'leads', count(*) FROM leads UNION ALL SELECT 'materials', count(*) FROM materials UNION ALL SELECT 'partner_campaigns', count(*) FROM partner_campaigns UNION ALL SELECT 'partner_code_deliveries', count(*) FROM partner_code_deliveries UNION ALL SELECT 'partner_code_batches', count(*) FROM partner_code_batches UNION ALL SELECT 'partner_campaign_codes', count(*) FROM partner_campaign_codes UNION ALL SELECT 'partner_campaign_operations', count(*) FROM partner_campaign_operations UNION ALL SELECT 'private_files', count(*) FROM private_files UNION ALL SELECT 'audit_logs', count(*) FROM audit_logs) TO 'conteggi.csv' WITH (FORMAT csv, HEADER)

COMMIT;
