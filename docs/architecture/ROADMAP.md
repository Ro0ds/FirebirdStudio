# Implementation and acceptance roadmap

The product-level four-phase roadmap is maintained in [`../ROADMAP.md`](../ROADMAP.md). This file tracks implementation slices and their acceptance evidence; it does not redefine the product phases.

The repository records v0.2.2 as the published Windows x64 baseline. The core TCP/IP scenario passed on Windows x64 with Firebird 2.5, 3, 4, and 5. Fedora package startup and the container runner passed. A database connection from the packaged app remains to be verified on Fedora. [Compatibility matrix](FIREBIRD-COMPATIBILITY.md)

| Phase | Scope | Acceptance evidence | Status |
|---|---|---|---|
| 0 | Repository foundation and desktop shell | Restore/build/run on all three OS families | Windows x64 packages published. Linux x64 package builds on CI and starts on Fedora. Further distro and macOS verification pending. |
| 1A | Connection profiles and connection testing | Profile validation and persistence tests, integration tests on FB 2.5, 3, 4, 5 | Registration fields and deterministic tests implemented. Embedded FB 5.0.4 smoke and TCP/IP session open/close on all four versions passed. |
| 1B | Persistent secure credential storage | Native keyring integration tests on Windows, macOS, Linux; fail-closed behavior | Latchkey adapter and remember/forget UI implemented provisionally; automated adapter tests use a fake; native platform integration tests pending |
| 1C | Active connection/session lifecycle and reliability | Connect/disconnect, state transitions, detailed errors, SQL recovery, staged connection diagnostics, concurrency and disposal tests | Session lifecycle, diagnostic reporting, and editor recovery implemented. The FB 5.0.4 embedded smoke covered connection switching, queued cancellation, and restoration after restart. Broader integration pending. |
| 1D | Database creation on the active instance | Create, reopen, query, and reject an existing target | Passed with Firebird 5.0.4 over TCP/IP. [Creation workflow](CONNECTION-MANAGER.md#create-a-database) |
| 1E | Managed embedded engines | Validate both download settings and create and reopen with the selected engine | Passed on Windows x64 with Firebird 2.5.9, 3.0.14, 4.0.7, and 5.0.4. |
| 2 | Metadata explorer | Verified metadata fixtures per server version | Read-only catalog includes system tables and category totals. Table listing, search, columns, and table DDL passed over TCP/IP on all four versions. The FB 5.0.4 embedded smoke also covered paging and view and trigger DDL. |
| 3 | SQL editor and execution | Parameters, transactions, cancellation, errors, multi-statement behavior | Per-editor queues, typed parameters, script file tabs, `SET TERM`, ordered batches with success dependencies, manual Commit/Rollback, and local query history are implemented. Scripts and manual transactions passed on embedded 2.5, 4.0, and 5.0. Batch success and dependency skips were verified on embedded 2.5. Expanded TCP/IP validation remains pending. |
| 4 | Data grid and record editor | Paging, sorting, filtering, safe updates | Cursor paging and a five-page history in Results, bidirectional table paging in Data, and the experimental viewport-rendered grid in both views are implemented. Wide-table tests on the Copan database validated paging and reduced memory use. Accessibility, filtering, and record editing remain pending. |
| 5 | Object editors | Round-trip DDL tests for tables, views, procedures, triggers, domains, indexes | Not implemented |
| 6 | Security administration | Roles, users, grants, privilege tests | Not implemented |
| 7 | Backup, restore, validation, statistics | Utility compatibility and failure recovery tests | Not implemented |
| 8 | Schema comparison | Deterministic diff tests across versions | Not implemented |
| 9 | Data comparison and synchronization | Preview, transaction strategy, conflict handling, rollback tests | Not implemented |
| 10 | Monitoring and diagnostics | Version-aware monitoring queries and permissions behavior | Not implemented |
| 11 | Import/export | Encoding, nulls, decimals, dates, large-file tests | Planned. Start with cancellable CSV streaming from a complete query result. |
| 12 | Release hardening | OS packaging, SBOM, license notices, security and regression suite | Windows x64 stable packaging and Linux x64 CI artifacts are in use. Stable Linux publication, macOS packaging, and a complete SBOM remain pending. |

No phase is complete merely because its UI exists. Each phase requires acceptance evidence.


## Read-only metadata explorer (initial milestone)

- [x] Read user tables (including global temporary tables) and views from `RDB$RELATIONS`.
- [x] Browse and search system tables and display metadata category totals.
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
- [x] Page domain metadata in batches of 200; request more objects on demand instead of rendering the full catalog at once.
- [ ] Add expression/source details for CHECK constraints and expression indexes.
- [ ] Add object-specific child nodes for triggers and views.
- [x] Run the core catalog scenario against Firebird 2.5, 3, 4, and 5 over TCP/IP.

The explorer remains read-only. It does not execute user SQL or modify database metadata. Packaged procedure names are not yet disambiguated; additional object-specific navigation remains future work.


## Initial SQL execution and query history

- [x] Execute one SQL statement on the selected active connection.
- [x] Execute within an explicit transaction; commit after successful execution and attempt rollback on failure.
- [x] Support asynchronous execution cancellation.
- [x] Page editor SELECT results with Next and Previous, with 500 rows per page by default and up to five loaded pages in memory per editor.
- [x] Persist the latest 250 submitted statements locally, including failed/cancelled attempts.
- [x] Restore a history entry into the SQL editor on double-click.
- [x] Bind typed named parameters through the Firebird provider.
- [x] Run multi-statement files with `SET TERM`, source-line diagnostics, progress, and cancellation.
- [x] Run ordered batches with success prerequisites, per-file outcomes, and skip reasons.
- [x] Keep a manual transaction per editor with Commit and Rollback.
- [ ] Add multiple result sets, on-demand counts, and safe editing of records.
- [ ] Extend the TCP/IP matrix to cover script batches and manual editor transactions on all four target versions.

Query history stores SQL text exactly as submitted. It is local application data, not a credential store; users should avoid embedding secrets in SQL literals.
