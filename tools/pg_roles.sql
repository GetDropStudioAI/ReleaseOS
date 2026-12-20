-- REOS-229: the two Postgres roles the app runs as (docs/TENANCY.md, "Roles"). Run ONCE per server by a superuser, never by the app:
--
--   psql "$ADMIN_DSN" -v ON_ERROR_STOP=1 -v app_password="$APP_PW" -v host_password="$HOST_PW" [-v dbname=reos] [-v app_role=reos_app] [-v host_role=reos_host] -f tools/pg_roles.sql
--
-- Passwords come from your secret store through the shell (they are psql variables here, never written into this file or the database's migration history).
--   application role : LOGIN, NOSUPERUSER, NOBYPASSRLS, NOCREATEDB, NOCREATEROLE. Owns nothing. The tenant row-level-security policies hold it: no tenant, RE002; another tenant's row, invisible.
--                      Db:Postgres:ConnectionString. The host grants it table and sequence rights at every start (PgSchemaMigrator), so it needs nothing from this script but the login.
--   host role        : LOGIN, NOSUPERUSER, BYPASSRLS. Owns the database and so the tables. Applies the schema, answers the sign-in lookup (an account is found by email or subject before its tenant is known),
--                      and runs the outer loop of background services (work that declared TenantScope.HostWide). Db:Postgres:HostConnectionString.
-- Idempotent: running it again resets the passwords and the attributes, and creates `dbname` (when given and missing) owned by the host role.
\if :{?app_role} \else \set app_role reos_app \endif
\if :{?host_role} \else \set host_role reos_host \endif
\if :{?app_password} \else \echo 'pg_roles.sql: pass -v app_password=... (from your secret store)' \quit \endif
\if :{?host_password} \else \echo 'pg_roles.sql: pass -v host_password=... (from your secret store)' \quit \endif

SELECT format('CREATE ROLE %I', :'app_role') WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'app_role') \gexec
SELECT format('CREATE ROLE %I', :'host_role') WHERE NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = :'host_role') \gexec
ALTER ROLE :"app_role"  WITH LOGIN NOSUPERUSER NOBYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD :'app_password';
ALTER ROLE :"host_role" WITH LOGIN NOSUPERUSER BYPASSRLS NOCREATEDB NOCREATEROLE NOREPLICATION PASSWORD :'host_password';

\if :{?dbname}
SELECT format('CREATE DATABASE %I OWNER %I', :'dbname', :'host_role') WHERE NOT EXISTS (SELECT 1 FROM pg_database WHERE datname = :'dbname') \gexec
ALTER DATABASE :"dbname" OWNER TO :"host_role";
GRANT CONNECT ON DATABASE :"dbname" TO :"app_role";
\endif
