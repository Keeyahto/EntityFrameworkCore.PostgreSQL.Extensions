# Changelog

## Unreleased

- Target .NET 11 with EF Core 11 and Npgsql 11 in preview.8. Verify PostgreSQL 16.14, 18.4 and 19.0. Npgsql's default SQL target is 16.0 and its non-retrying query strategy propagates native PostgreSQL exceptions directly. `InsertOrLockAsync` requires PostgreSQL 19 and uses a caller-owned transaction.

- Add `InsertOrLockAsync<TEntity>` for one-row PostgreSQL 19 insert-or-select with `FOR UPDATE`, primary-key conflict selection, EF materialization and an explicit tracking mode.

- Add complete ordered UUID-set update locks within the closed root grammar, preserving exact target and ordering validation.
- Add an offset-typed server clock expression and one-sample, whole-millisecond server expiry calculation with a representable timestamp bound.

- Reorganize documentation into matching English/Russian guides, add a local VitePress site and an optional manual GitHub Pages workflow, and consolidate agent instructions for code and documentation.
- Fix insert-ignore mapping for ordinary tables when the model has a default schema; reject actual view mappings before opening the connection.
- Admit C#'s paired methodless `short`-to-`int` conversions around a directly mapped member and short value in built-in equality predicates; retain rejection of other conversions and computed members.
- Select the expression-interceptor row-lock implementation with parameterless `UsePostgreSqlExtensions()` registration; remove the experimental carrier selector and alternate translation paths.
- Restrict lock queries to the documented root grammar and validate original expressions, mapping, final SQL scope, current transactions, service composition and cached selection bounds.
- Validate insert-ignore mappings and typed values before opening a connection; preserve selected-conflict, tracking and caller-transaction semantics.
- Add a typed single server-clock read and strengthen PostgreSQL command/provider guards.
- Add an isolated local-package consumer and CI verification. Preview.6 remains the previous local package for .NET 10.
