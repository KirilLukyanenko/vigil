# ADR-008: Database per service

Status: accepted (2026-11-24)

## Decision
Each service owns its database and credentials; no service reads another's tables. In the lab they are separate
databases on one Postgres cluster (CloudNativePG) to save resources; in production they would be separate
clusters. Data access is Npgsql and Dapper with explicit SQL, because the ledger's locking and constraints should
be visible in code review, not hidden in an ORM. Migrations are plain SQL files applied at startup under an
advisory lock.
