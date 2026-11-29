-- Deliberately incomplete operator bundle: run the shipped preflight, but
-- provide no sibling check-financial-login.sql. Works on read-only CI mounts.
\ir ../../../ops/check-public-schema-create.sql
