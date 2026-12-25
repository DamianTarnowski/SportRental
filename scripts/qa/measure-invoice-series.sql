-- psql -X -v ON_ERROR_STOP=1 -f scripts/qa/measure-invoice-series.sql
-- Synthetic rows in this session only. No application tables are queried.
-- The three numeric results must match. Compare scan type and rows touched.
BEGIN;
CREATE TEMPORARY TABLE rs_invoice_lookup ("TenantId" uuid NOT NULL, "Number" varchar(40) NOT NULL, PRIMARY KEY ("TenantId", "Number")) ON COMMIT DROP;
INSERT INTO rs_invoice_lookup ("TenantId","Number")
 SELECT '00000000-0000-0000-0000-000000000022'::uuid, 'FV/' || y || '/' || lpad(i::text, greatest(4,length(i::text)), '0')
 FROM generate_series(1,20000) i CROSS JOIN generate_series(2025,2027) y;
INSERT INTO rs_invoice_lookup VALUES ('00000000-0000-0000-0000-000000000022','FV/2027/0032/KOR'),
 ('00000000-0000-0000-0000-000000000022','FV/2027/OTHER'),
 ('00000000-0000-0000-0000-000000000033','FV/2027/99999');
ANALYZE rs_invoice_lookup;
PREPARE rs_reference_max(uuid,text,text) AS
 SELECT MAX(substring(i."Number" FROM $2)::bigint)
 FROM rs_invoice_lookup i WHERE i."TenantId"=$1 AND i."Number" LIKE $3;
PREPARE rs_highest_serial(uuid,text) AS
 SELECT substring(i."Number" FROM '^FV/[0-9]{4}/([0-9]{1,18})$')::bigint AS serial
 FROM rs_invoice_lookup i WHERE i."TenantId"=$1 AND left(i."Number",8)=$2
 ORDER BY serial DESC NULLS LAST LIMIT 1;
EXECUTE rs_reference_max('00000000-0000-0000-0000-000000000022','^FV/2027/([0-9]{1,18})$','FV/2027/%');
EXECUTE rs_highest_serial('00000000-0000-0000-0000-000000000022','FV/2027/');
CREATE INDEX ix_bench_serial ON rs_invoice_lookup ("TenantId", (left("Number",8)), ((substring("Number" FROM '^FV/[0-9]{4}/([0-9]{1,18})$'))::bigint) DESC NULLS LAST);
ANALYZE rs_invoice_lookup;
EXECUTE rs_highest_serial('00000000-0000-0000-0000-000000000022','FV/2027/');
SELECT pg_relation_size('ix_bench_serial');

EXPLAIN (ANALYZE, BUFFERS) EXECUTE rs_reference_max('00000000-0000-0000-0000-000000000022','^FV/2027/([0-9]{1,18})$','FV/2027/%');
EXPLAIN (ANALYZE, BUFFERS) EXECUTE rs_highest_serial('00000000-0000-0000-0000-000000000022','FV/2027/');
DEALLOCATE rs_reference_max;
DEALLOCATE rs_highest_serial;
ROLLBACK;
