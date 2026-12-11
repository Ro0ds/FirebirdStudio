# Firebird Studio Roadmap

This roadmap tracks Firebird Studio as a cross-platform Firebird development and administration environment. Changes are delivered through PRs to `development` and validated against the relevant Firebird versions.

## Current stable release

**v0.3.0** ships portable Windows x64 packages and a self-contained Linux x64 archive. The current app includes SQL scripts and multiple results, custom formatting, bookmarks and snippets, result filtering and export, table editing, and schema comparison. [Published release](https://github.com/Ro0ds/FirebirdStudio/releases/tag/v0.3.0)

## Phase 1 — Reliability and quality of life

- [x] Run the automated Firebird 2.5, 3, 4, and 5 TCP/IP matrix on Windows x64 and Fedora.
- [x] Persistent SQL editor workspace across normal restarts and crash recovery, including tab rename and close.
- [x] Connection diagnostics.
- [x] Better error reporting and actionable diagnostic details.
- [ ] Performance testing with large catalogs and query results.
- [x] Keep connection-time metadata page retrieval off the UI thread so large catalogs do not freeze the window.
- [ ] Integration tests for the native credential stores on Windows, Linux, and macOS.

### Suggested next tasks

1. **Extend the Firebird regression matrix.** Run scripts and batches, multiple results, row and column deletion rollback, and schema migrations across Firebird 2.5, 3, 4, and 5. Include dependency ordering, representative non-ASCII metadata, and a post-migration comparison.
2. **Baseline large-database performance.** Measure connection-time catalog loading, search, paging, and repeated SQL executions. Record dispatcher delays and compare managed heap and process memory after clearing results and closing editor tabs. Use the [performance baseline guide](architecture/LARGE-DATABASE-PERFORMANCE.md).
3. **Broaden platform verification.** Smoke-test the Linux archive on two distributions beyond Fedora and verify credential-store round trips and failure handling on Windows, Linux, and macOS.
4. **Start backup and restore.** Add a version-aware workflow with progress and diagnostics. Verify it with a disposable database by backing it up, restoring to a new destination, and reading the restored data.

The Linux x64 package has a Fedora smoke baseline and is published by the stable release workflow. [Linux packaging guide](releasing/LINUX.md)

### Database creation and embedded engines

- [x] Create a database using the Firebird instance behind the active connection. The Firebird 5 TCP/IP smoke test covered creation, reopening, a query, and rejection of an existing target.
- [x] Select Firebird 2.5, 3.0, 4.0, or 5.0 when creating or opening a local database on Windows x64. Download on demand by default or download all engines under **Settings → Connections**. [Connection and download workflow](architecture/CONNECTION-MANAGER.md#create-a-database)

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

- [x] Text execution plan viewer in SQL Results, with copy and support for paged results. Embedded coverage passed on Firebird 2.5, 4.0, and 5.0. TCP/IP matrix validation is pending.
- [x] SQL parameters (named parameters with typed values and safe provider binding).
- [x] Custom SQL formatter layouts and nested-query formatting.
- [x] Query bookmarks and reusable snippets with slash completion.
- [x] On-demand BLOB previews, paged results, advanced filtering, and page export to CSV, XLSX, XLS, and text.
- [x] Multi-statement scripts with `SET TERM`, progress, cancellation, manual transaction controls, and ordered file batches with success prerequisites.
- [x] Multiple result sets and row editing from the table inspector and eligible query results.
- [ ] Expand Firebird version coverage for scripts, editable results, and procedural formatter cases.

## Phase 3 — Database intelligence

- [x] Schema comparison and migration SQL for supported objects across two active connections. Inspect definition differences, apply supported DDL in one transaction, and review any differences left after migration.
- [x] Visual and SQL table definition editing. Row deletions and column drops require explicit approval and roll back on failure.
- [ ] Expand migration regression coverage across versions and dependency cases.
- [ ] Data comparison and synchronization.
- [ ] Visual editors for other object types and visual database diagrams.
- [ ] Database monitoring and statistics.

## Phase 4 — Administration

- [ ] Backup and restore integration.
- [ ] Data import.
- [ ] User management.
- [ ] Generator and sequence management.
- [ ] Database validation.
- [ ] Advanced transaction and lock monitoring.

## Desktop identity and usability

The [desktop redesign plan](design/DESKTOP-REDESIGN.md) records the themes, workspace layout, accessibility checks, and milestones that led to v0.2.0. The [development and release workflow](releasing/DEVELOPMENT.md) describes how changes move from `development` to `main`.

Settings uses a left sidebar with General, SQL Editor, Connections, and Appearance. The desktop defaults to English and uses Brazilian Portuguese for strings missing from the English resource file. Change the language under **File → Settings → General → Language**, save, and restart.

## Product direction

Prioritize Firebird-specific depth, reliable support for older databases, fast metadata navigation, SQL development, and dependable administration. Avoid adding complexity or broad features without a clear benefit to Firebird users.
