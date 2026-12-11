# Implementation and acceptance roadmap

The product-level four-phase roadmap is maintained in [`../ROADMAP.md`](../ROADMAP.md). This file tracks implementation slices and their acceptance evidence; it does not redefine the product phases.

The stable release is [v0.3.0](https://github.com/Ro0ds/FirebirdStudio/releases/tag/v0.3.0), with Windows x64 and Linux x64 packages. The core TCP/IP scenario has a historical baseline on Windows x64 across Firebird 2.5, 3, 4, and 5, and the container runner completed on Fedora. The [compatibility matrix](FIREBIRD-COMPATIBILITY.md) records the scope of that evidence.

| Phase | Scope | Acceptance evidence | Status |
|---|---|---|---|
| 0 | Repository foundation and desktop shell | Restore/build/run on all three OS families | Windows x64 and Linux x64 packages published. Broader Linux and macOS verification pending. |
| 1A | Connection profiles and connection testing | Profile validation and persistence tests, integration tests on FB 2.5, 3, 4, 5 | Registration fields and deterministic tests implemented. Embedded FB 5.0.4 smoke and TCP/IP session open/close on all four versions passed. |
| 1B | Persistent secure credential storage | Native keyring integration tests on Windows, macOS, Linux; fail-closed behavior | Latchkey adapter and remember/forget UI implemented provisionally; automated adapter tests use a fake; native platform integration tests pending |
| 1C | Active connection/session lifecycle and reliability | Connect/disconnect, state transitions, detailed errors, SQL recovery, staged connection diagnostics, concurrency and disposal tests | Session lifecycle, diagnostic reporting, and editor recovery implemented. The FB 5.0.4 embedded smoke covered connection switching, queued cancellation, and restoration after restart. Broader integration pending. |
| 1D | Database creation on the active instance | Create, reopen, query, and reject an existing target | Passed with Firebird 5.0.4 over TCP/IP. [Creation workflow](CONNECTION-MANAGER.md#create-a-database) |
| 1E | Managed embedded engines | Validate both download settings and create and reopen with the selected engine | Passed on Windows x64 with Firebird 2.5.9, 3.0.14, 4.0.7, and 5.0.4. |
| 2 | Metadata explorer | Verified metadata fixtures per server version | Read-only catalog implemented. Table listing, search, columns, and table DDL passed over TCP/IP on all four versions. The FB 5.0.4 embedded smoke also covered paging and view and trigger DDL. |
| 3 | SQL editor and execution | Parameters, transactions, cancellation, errors, multi-statement behavior documented | Scripts, batches, multiple result sets, manual transactions, plan viewing, history, bookmarks, snippets, and custom formatting shipped. Repeat the matrix with the current integration suite. |
| 4 | Data grid and record editor | Paging, sorting, filtering, safe updates | Paging, filtering, BLOB previews, page export, row editing, and staged row deletion shipped. Opt-in embedded tests cover keyed updates and deletion rollback. |
| 5 | Object editors | Round-trip DDL tests for tables, views, procedures, triggers, domains, indexes | User table definition editing and staged column drops shipped. Embedded tests cover schema rollback. Editors for other objects remain planned. |
| 6 | Security administration | Roles, users, grants, privilege tests | Not implemented |
| 7 | Backup, restore, validation, statistics | Utility compatibility and failure recovery tests | Not implemented |
| 8 | Schema comparison | Deterministic diffs and migration tests across versions | Schema diff, migration SQL, transactional apply, and post-apply comparison shipped. Opt-in embedded tests cover dependency and rollback cases. Cross-version coverage remains open. |
| 9 | Data comparison and synchronization | Preview, transaction strategy, conflict handling, rollback tests | Not implemented |
| 10 | Monitoring and diagnostics | Version-aware monitoring queries and permissions behavior | Not implemented |
| 11 | Import/export | Encoding, nulls, decimals, dates, large-file tests | Page export to CSV, XLSX, XLS, and text shipped, including readable BLOB content. Data import remains planned. |
| 12 | Release hardening | OS packaging, SBOM, license notices, security and regression suite | Windows x64 and Linux x64 packaging and PR validation are in use. macOS packaging and a complete SBOM remain open. |

No phase is complete merely because its UI exists. Each phase requires acceptance evidence.


## Read-only metadata explorer (initial milestone)

- [x] Read user tables (including global temporary tables) and views from `RDB$RELATIONS`.
- [x] Read user procedures from `RDB$PROCEDURES`.
- [x] Read user triggers from `RDB$TRIGGERS`.
- [x] Read user indexes from `RDB$INDICES`.
- [x] Read user domains from `RDB$FIELDS`.
- [x] Expose metadata through the active session only; no separate credential prompt.
- [x] Use asynchronous catalog reads and cancellation-aware provider calls.
- [x] Display discovered objects in an expandable category tree.
- [x] Expand tables to show columns and basic type/domain/nullability details.
- [x] Expand tables to show primary, unique, foreign-key, CHECK, and NOT NULL constraints.
- [x] Show foreign-key target tables/columns and ON UPDATE / ON DELETE rules.
- [x] Allow the metadata pane height to be resized.
- [x] Expand standalone index nodes to show ordered index segments and catalog selectivity.
- [x] Expand procedures to show ordered input/output parameters and procedure source.
- [x] Persist top-level metadata category ordering; moving a category keeps its children attached.
- [x] Persist light/dark theme selection.
- [x] Load complete metadata categories in the background and virtualize the object tree during browsing.
- [x] Show catalog source for CHECK constraints and expression indexes.
- [x] Show trigger properties and source, and the base relations referenced by views.
- [x] Browse and search stored functions, legacy external UDFs, and a version-aware reference list of built-in Firebird functions.
- [ ] Validate the expanded metadata scenario on Firebird 3 and repeat the full TCP/IP matrix.
- [ ] Verify catalog queries against real Firebird 2.5, 3, 4, and 5 databases.

The explorer remains read-only. It does not execute user SQL or modify database metadata. Packaged procedure names are not yet disambiguated; additional object-specific navigation remains future work.


## SQL execution and query history

- [x] Execute one SQL statement on the selected active connection.
- [x] Execute within an explicit transaction; commit after successful execution and attempt rollback on failure.
- [x] Support asynchronous execution cancellation.
- [x] Page through standalone results with a configurable page size. Select result previews from multiple row-returning script commands.
- [x] Persist the latest 250 submitted statements locally, including failed/cancelled attempts.
- [x] Restore a history entry into the SQL editor on double-click.
- [x] Bind typed named parameters through the Firebird provider.
- [x] Run multi-statement scripts in automatic or manual transactions, and edit rows from eligible results.
- [ ] Repeat the current script, transaction, and paging suite across Firebird 2.5, 3, 4, and 5. Extend real-server coverage to table editing and schema migrations.

Query history stores SQL text exactly as submitted. It is local application data, not a credential store; users should avoid embedding secrets in SQL literals.
