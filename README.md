# Firebird Studio

A cross-platform, open-source Firebird database IDE foundation for Windows, Linux, and macOS.

> **Project status: functional early-development release.** Connection management, metadata exploration, SQL editing/execution, query history, editor recovery, and staged connection diagnostics are implemented. It is not yet a complete IBExpert replacement.

The current stable release is **Firebird Studio 0.3.0**. It ships portable Windows x64 packages with and without the .NET runtime and a self-contained Linux x64 archive. [Download v0.3.0](https://github.com/Ro0ds/FirebirdStudio/releases/tag/v0.3.0) · [Product roadmap](docs/ROADMAP.md)

## Technology

- C# / .NET 10
- Avalonia UI 12.1.6
- AvaloniaEdit 12.0.0
- Firebird ADO.NET provider 10.3.4
- Latchkey 0.1.0 for native OS credential storage (provisional)
- MIT license for original project code
- Third-party dependencies retain their own licenses

## Implemented in this milestone

- Create, edit, list, and delete local connection profiles.
- Create a database on the Firebird instance behind the active connection and optionally save a profile for the new database.
- On Windows x64, create or open a local database with Firebird 2.5, 3.0, 4.0, or 5.0. The default downloads the selected embedded engine as needed. To prepare all four engines, choose **File → Settings → Connections → Embedded Firebird → Download all engines**.
- Register remote TCP/IP and embedded connection profiles, including a local alias, server/port, database path or server-side alias, user, role, character set, SQL dialect, and client library path for embedded mode.
- Configure provider-level packet size, fetch size, database cache pages, pooling limits/lifetime, compression, database-trigger suppression, and garbage-collection behavior.
- Validate connection mode requirements and advanced option ranges, including the provider restriction against combining trigger suppression with pooling.
- Persist non-secret profile metadata as JSON in the current user's application-data directory.
- Write profile files atomically and restrict Unix directory/file permissions to the current user.
- Diagnose Firebird connections in stages: profile validation, DNS resolution, TCP reachability, and provider handshake/authentication, with elapsed times and detailed failure information.
- Connect and disconnect long-lived Firebird sessions from the desktop connection list. Choose a detailed or minimal connection list and a light or dark theme. These preferences are saved locally.
- In **File → Settings**, customize the execution shortcut, pick accent and SQL selection colors, or choose English or Brazilian Portuguese. The language change applies after restart.
- Run SQL with typed named parameters, execute scripts with multiple result sets, and queue script files with success prerequisites. Use automatic or manual transactions and view an execution plan when the provider supplies one.
- Save bookmarks and reusable snippets, use slash completion, and format SQL with `Ctrl+Shift+F`. Set a custom formatter layout in **File → Settings → SQL Editor**.
- Page through query results, sort and filter the current page, and export it to CSV, XLSX, XLS, or tab-separated text. Double-click a BLOB to load its preview. Table filters run before paging.
- Edit rows from eligible tables and SQL results. Use the visual designer or SQL to change table definitions. Approve staged row deletions and column drops explicitly.
- Compare schemas across two active connections, inspect source and target differences, and preview or apply migration SQL for supported objects.
- Open Messages on errors. The primary diagnostic is highlighted, and **Full exception** reveals the SQL context and stack trace when available.
- Maintain a timestamped Messages history, newest first, with severity labels and icons, short summaries, and copyable details.
- Save open SQL tabs, titles, contents, and the active tab 700 ms after typing stops or immediately with `Ctrl+S`. The workspace is restored after normal exit or unexpected shutdown. Tabs can be renamed or closed from their context menu.
- Switch from Messages to Results after successful SQL execution when Messages is currently selected.
- Keep active provider connections owned by an application-level session manager, with duplicate-session prevention and deterministic asynchronous disposal.
- Display active session count and server version; close active sessions when the main window closes.
- Disable provider connection pooling for connection tests so a test establishes a fresh physical connection; apply saved pool settings to active sessions.
- Keep passwords out of the profile model and JSON file. Optionally remember passwords through Windows Credential Manager, macOS Keychain, or Linux Secret Service; passwords remain manually enterable when that facility is unavailable.

## Explicitly not implemented yet

- Native credential-store integration is provisional and still requires platform-specific integration tests.
- Additional connection and metadata preferences such as object-name capitalization, startup auto-connect, idle disconnect, and pre/post-connect scripts.
- Legacy NetBEUI/SPX transports and trusted authentication; neither is exposed until support is verified for the cross-platform provider targets.
- Data comparison and synchronization, data import, backup and restore, and database monitoring.
- macOS release packages.

The `ISecureCredentialStore` abstraction is implemented by an Infrastructure adapter backed by Latchkey. The adapter uses only the native OS credential backend and does not configure a plaintext fallback. Latchkey is a provisional early-stage dependency until Windows, macOS, and Linux native integration tests pass.

## Requirements

- .NET 10 SDK
- Internet access for the first NuGet restore
- A reachable Firebird server/database to exercise connection testing

## Build and run

From the repository root:

```bash
dotnet restore FirebirdStudio.sln
dotnet build FirebirdStudio.sln --no-restore
dotnet run --project src/FirebirdStudio.Desktop/FirebirdStudio.Desktop.csproj
```

The connection profile editor can be used without a Firebird server. The connection test requires a real server and valid credentials.

## Platform notes

Windows x64 and Linux x64 are the current published release targets. See the [Linux portable package guide](docs/releasing/LINUX.md) for prerequisites, the [platform support policy](docs/architecture/PLATFORM-SUPPORT.md) for validation scope, and the [Windows packaging guide](docs/releasing/WINDOWS.md) for release instructions.

## Security notes

- Connection profiles contain no password property.
- Never add passwords to JSON, logs, exception telemetry, or command-line arguments.
- The connection prompt can load a remembered password from the OS credential store and lets the user remember or forget it after a successful connection. Connection tests still ask for a password and clear the field afterwards.
- The Firebird provider receives a connection string containing the password in process memory; this is currently unavoidable with the provider API used here. Clearing the UI field does not guarantee zeroization of immutable managed strings.
- If the OS credential facility is unavailable, password saving fails closed; manual one-session connection remains available without writing a plaintext fallback.
- The persistent SQL editor workspace writes open editor tabs to local application data 700 ms after typing stops or immediately on `Ctrl+S`. It is retained across normal application exits and unexpected shutdowns. Like query history, it contains SQL text; avoid embedding secrets in SQL statements.
- Query history stores the exact submitted SQL locally, including literals, and retains the latest 250 executions. Double-click an entry to restore it. Bound parameters are prompted for again. See the [SQL workflow guide](docs/architecture/SQL-EXECUTION.md) for transaction behavior, paging, and result editing.

Press `F9` by default to execute a statement or run a script tab. To run several statements from a regular SQL tab, choose **Query → Execute SQL script**. Set a custom shortcut under **File → Settings → SQL Editor → Keyboard shortcuts**.

## License

Original Firebird Studio code in this repository is licensed under MIT. See `LICENSE`.
Third-party packages and tools are not relicensed by this project. See `docs/licensing/DEPENDENCIES.md` and preserve their required notices.


## Automated tests

A test project is included at `tests/FirebirdStudio.Tests`. It covers connection-profile validation, profile JSON persistence and fail-closed loading, provider connection-string mapping, session lifecycle using a fake provider connection, the credential adapter using an in-memory fake `ILatchkey`, SQL completion, formatter behavior, and DDL previews. The fake vault is test-only and is never used by the application.

Run the suite from the solution root:

```powershell
dotnet test
```

The default test run uses deterministic fixtures. The [opt-in TCP/IP suite](tests/README.md#real-firebird-tcpip-integration) exercises Firebird 2.5, 3.0, 4.0, and 5.0 using disposable databases. Native credential-store round-trip tests on Windows, macOS, and Linux remain separate platform integration tests.


## Metadata explorer and table inspector

The read-only explorer browses user and system tables, views, procedures, triggers, indexes, domains, generators, stored functions, and UDFs on the active connection. It also lists built-in functions. Categories load in batches of up to 200 objects as you scroll. The tree shows columns, constraints, ordered key/index segments, and procedure parameters and source where available. Category order is saved locally.

Table and view inspectors display field metadata and browse data in server-side pages of 200 rows. User tables can also expose row and definition editing. Tables show constraints and a generated `CREATE TABLE` draft. View, trigger, and procedure inspectors format the corresponding source read from Firebird. Review the table draft before reusing it in a migration.

See the [metadata explorer guide](docs/architecture/METADATA-EXPLORER.md) and [SQL workflow guide](docs/architecture/SQL-EXECUTION.md) for details. Real-server integration coverage for Firebird 2.5, 3, 4, and 5 is tracked in the [compatibility matrix](docs/architecture/FIREBIRD-COMPATIBILITY.md).
