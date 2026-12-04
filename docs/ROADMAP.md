# Firebird Studio Roadmap

This roadmap tracks Firebird Studio as a cross-platform Firebird development and administration environment. Changes are delivered through PRs to `development` and validated against the relevant Firebird versions.

## Published baseline and development

**v0.2.2** is the published Windows x64 baseline recorded in this repository. Items checked below are implemented on `development`, where the source version is **0.2.3**. [v0.2.2 release notes](releasing/0.2.2.md)

## Phase 1 — Reliability and quality of life

- [x] Run the core automated Firebird 2.5, 3, 4, and 5 TCP/IP matrix on Windows x64 and validate the container runner on Fedora.
- [x] Persistent SQL editor workspace across normal restarts and crash recovery, including tab rename and close.
- [x] Connection diagnostics.
- [x] Better error reporting and actionable diagnostic details.
- [x] Establish a real-database performance baseline and validate wide result sets and table paging on a 45 GB database.
- [x] Keep connection-time metadata page retrieval off the UI thread so large catalogs do not freeze the window.
- [x] Display system tables and metadata category totals in Database Objects.
- [x] Add double-click connection and disconnection with configurable password and confirmation prompts.
- [x] Give each SQL editor its own results, messages, and execution queue, with elapsed-time feedback and cancellation.
- [x] Page SQL results with a configurable page size and Previous/Next navigation over up to five recently loaded pages per tab.
- [x] Offer the lightweight grid in SQL Results and table Data behind **Enable experimental features**.
- [ ] Integration tests for the native credential stores on Windows, Linux, and macOS.

### Follow-up validation

- [ ] Validate keyboard navigation, screen readers, clipboard, and themes before deciding whether to make the experimental grid the default.
- [ ] Investigate remaining idle and post-use memory across repeated query, tab-close, and reconnect cycles. [Performance baseline guide](architecture/LARGE-DATABASE-PERFORMANCE.md)
- [ ] Run the expanded script and transaction scenarios over TCP/IP on Firebird 2.5, 3, 4, and 5.

GitHub Actions builds the Linux x64 package. Fedora startup and the container runner were verified. A database connection from the packaged app on Fedora, tests on two additional distributions, and publication of a stable Linux package remain follow-up work. [Linux packaging guide](releasing/LINUX.md)

### Database creation and embedded engines

- [x] Create a database using the Firebird instance behind the active connection. The Firebird 5 TCP/IP smoke test covered creation, reopening, a query, and rejection of an existing target.
- [x] Select Firebird 2.5, 3.0, 4.0, or 5.0 when creating or opening a local database on Windows x64. Download on demand by default or download all engines from Settings. [Connection and download workflow](architecture/CONNECTION-MANAGER.md#create-a-database)

### Reliability already delivered

- Better error reporting, including immediate on-screen error feedback, automatic navigation to Messages, and detailed exception information.
- A timestamped Messages history, newest first, with severity labels and icons, short summaries, and copyable details.
- Persistent SQL editor workspace saves after typing pauses and on `Ctrl+S`, with footer confirmations. The workspace is retained on normal exit and restored on the next launch.
- All open editor tabs, titles, contents and active-tab selection are restored. Unexpected shutdowns are covered by the same durable workspace file.
- Editor tabs can be renamed or closed from their context menu; closing a tab removes its contents from the saved workspace. At least one blank editor remains available.
- The new-editor (+) tab stays immediately after the SQL editor tabs as tabs are added or closed.
- Ctrl+Click on a recognized database identifier in SQL Editor opens its table, view, procedure, trigger, or index inspector; an unambiguous field reference opens its owning table or view.
- Double-clicking supported objects in Database Objects opens their inspector. Double-clicking a constraint/key navigates to its owning table.
- Successful SQL execution switches from Messages to Results when Messages is currently selected.
- Connection diagnostics that distinguish host resolution, TCP reachability and the Firebird provider/authentication stage.

## Phase 2 — SQL development

- [x] SQL parameters (named parameters with typed values and safe provider binding).
- [x] Open SQL files in dedicated script tabs and execute statements in order with `SET TERM`, progress, and cancellation.
- [x] Run multiple SQL files in a configurable order with success prerequisites, per-file outcomes, and skip reasons.
- [x] Use automatic commits or per-editor manual transactions with Commit and Rollback. The internal executor supports explicit transaction boundaries in automatic-mode scripts.
- [ ] **Next proposed feature: CSV export.** Stream a complete query result to a file with cancellation, including rows outside the current grid page.
- [ ] Execution plan viewer.
- [ ] SQL formatter (under revision: validate DML, DDL, procedural SQL, token preservation and spacing across Firebird 2.5/3/4/5 before marking complete).
- [ ] Query bookmarks and reusable snippets.
- [ ] BLOB viewer, result filtering, and record editing with transaction controls.
- [ ] On-demand result counts and multiple result sets.

## Phase 3 — Database intelligence

- Schema comparison and migration SQL generation.
- Visual database diagrams.
- Database monitoring.
- Database statistics.

## Phase 4 — Administration

- Backup and restore integration.
- User management.
- Generator/sequence management.
- Database validation.
- Advanced transaction and lock monitoring.

## Desktop identity and usability

The [desktop redesign plan](design/DESKTOP-REDESIGN.md) records the themes, workspace layout, accessibility checks, and milestones that led to v0.2.0. The [development and release workflow](releasing/DEVELOPMENT.md) describes how changes move from `development` to `main`.

The desktop app defaults to English and uses Brazilian Portuguese for strings missing from the English resource file. Choose **English** or **Português (Brasil)** in **File → Settings → Language**, save, and restart Firebird Studio to apply the change.

## Product direction

Prioritize Firebird-specific depth, reliable support for older databases, fast metadata navigation, SQL development, and dependable administration. Avoid adding complexity or broad features without a clear benefit to Firebird users.
