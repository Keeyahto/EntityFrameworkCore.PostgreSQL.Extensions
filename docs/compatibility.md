# Compatibility

These guides describe package **0.1.0-preview.8**, one `net11.0` runtime assembly. The API is a preview and may change. Public NuGet package availability and a stable API commitment have not been established. [Getting started](getting-started.md) uses a locally built package.

<a id="reference-api"></a>
## Reference combination

| Component | Reference value |
|---|---|
| Target framework | `net11.0` |
| Repository SDK request | `11.0.100`, `latestFeature`, prereleases disabled |
| Reference resolved SDK | `11.0.100` |
| EF Core Relational | `11.0.1` |
| Npgsql EF Core provider | `11.0.0` |
| Npgsql | `11.0.0` |
| Npgsql NodaTime plugin for coexistence checks | `11.0.0` |
| Npgsql SQL-generation target | `16.0` |

| PostgreSQL | Immutable test image |
|---|---|
| `16.14` | `postgres:16-alpine@sha256:33f923b05f64ca54ac4401c01126a6b92afe839a0aa0a52bc5aeb5cc958e5f20` |
| `18.4` | `postgres:18@sha256:32ca0af8e77bfb8c6610c488e4691f83f972a3e9e64d3b02facf3ab111ad5500` |
| `19.0` | `postgres:19.0-trixie@sha256:4ea94de574c17f0372722806c949757050fbb1cd7648410fe45d6bba275cc00e` |

Each row selects the server for the full provider suite and isolated package consumer. `InsertOrLockAsync` requires PostgreSQL 19 or later; current provider and package-consumer checks exercise PostgreSQL 19.0 using the pinned image. PostgreSQL 16.14 and 18.4 continue to cover the existing APIs. The context-isolation and capability checks also exercise explicit SQL targets 14.0 and 15.0 on these servers. Server compatibility is confined to the table.

The SDK request permits feature-band roll-forward; consumers are not required to pin SDK `11.0.100`. The library does not change a consuming application's SDK policy.

<a id="dependency-api"></a>
## Dependency ranges and support

Package metadata declares EF Core Relational `[11.0.1,12.0.0)` and Npgsql/provider `[11.0.0,12.0.0)`. Those intervals allow NuGet resolution within major 11. They do not certify every admitted patch. The table above is the reference combination for provider and package checks; assess a different combination against its own verification.

The row-lock SQL generator uses version-sensitive provider internals. Updating EF/Npgsql requires relevant compilation, real-provider and isolated package-consumer checks. Extra TFMs, EF Core 8/9/10, other PostgreSQL patches/majors, NativeAOT and trimming are outside the verified support described here. Broader support needs an explicit decision and checks for the additional boundaries.

<a id="feature-api"></a>
## Capability boundaries

| Family | Current scope |
|---|---|
| [Locking](query-integration.md) | Closed root-entity grammar, complete ordered UUID sets and transaction-scoped advisory keys; general JOIN/projection remains outside the lock grammar |
| [Data and transactions](internal-mechanisms.md) | One-row selected-key insert-ignore, PostgreSQL 19 primary-key insert-or-lock, clock mapping/typed read and read-only command with documented mapping and transaction limits |
| [Configuration and diagnostics](capabilities.md) | Explicit read-only database requirement probe; application owns readiness and target selection |

Supported registration includes normal contexts, factories and pools with the Npgsql provider; manual internal service-provider composition and competing query-generator/translator replacements are excluded. Additive NodaTime behavior is checked separately. No automatic transaction, retry or application recovery policy is supplied.

<a id="release-api"></a>
## Verification and releases

Windows CI builds the library, runs unit tests and packs the candidate. Each Linux matrix job builds and runs the full provider suite, then executes the isolated consumer against the same candidate archive. Container tests require Docker or a compatible runtime. Commands are in [Contributing](https://github.com/Keeyahto/EntityFrameworkCore.PostgreSQL.Extensions/blob/develop/CONTRIBUTING.md).

A support claim needs the corresponding actual results. Build, provider execution, local package construction, isolated consumption and publication each establish different facts. Old run reports and test counts are retained through Git history; current guides state contracts and instructions. Neither a configured workflow nor this page establishes a successful current run or a published release.

Once an artifact is released or selected by a consumer using an exact version/hash, keep it immutable. Publish a changed artifact under a new version. Documentation-only edits can be committed independently; if an embedded README is repackaged for distribution, it is a different package artifact. Release notes belong in the changelog, and package publication requires maintainer authorization and actual account rights.
