# Connection manager design

## Registration profile

`ConnectionProfile` stores non-secret registration settings. The profile name is the local database alias shown in the connection list. The database field accepts either a server-side database file path or a server-side alias.

### General settings

- Remote Firebird server over TCP/IP, or an embedded client/server library connection
- Host and TCP port for remote connections
- Database path or server-side alias
- User name and optional role
- Character set and SQL dialect
- Connection timeout
- Native client library path (required for embedded mode and not accepted for remote mode)

The Firebird .NET provider's `Default` server type is used for remote connections; `Embedded` is used for embedded connections. NetBEUI and SPX are not offered: they are legacy IBExpert protocol choices and are not part of this cross-platform provider workflow. A local server can still be reached over TCP/IP by using `localhost` as the host.

### Advanced provider settings

The editor exposes provider connection-string settings that are supported by the selected Firebird .NET provider:

- Packet size
- Fetch size
- Database cache pages
- Connection pooling, minimum/maximum pool size, and connection lifetime
- Wire compression
- Suppress database triggers
- Disable garbage collection

The provider does not permit connection pooling together with suppressed database triggers; profile validation rejects that combination. Suppressing database triggers can bypass database-side business rules and is off by default. Disabling garbage collection is also off by default.

A connection test always disables pooling so it tests a newly opened connection rather than reusing an existing pooled connection. Pool configuration is applied to active sessions; connection tests always bypass pooling.

### Deliberately not exposed as connection options

IBExpert includes options that belong to its own UI, metadata explorer, SQL editor, startup workflow, or backup/restore tools rather than the database attachment itself. Examples include capitalization of displayed object names, font character set, metadata cache, SQL plan display, performance analysis, auto-connect at startup, idle disconnect, backup defaults, and scripts before/after connect. These should be implemented in their corresponding Firebird Studio feature areas instead of being stored as inert connection fields.

The provider path also does not expose IBExpert's legacy NetBEUI/SPX transports or its proprietary additional-connect-parameter UI. Trusted authentication is not exposed until it can be verified across the supported provider and Firebird server versions.

## Password handling

A password is deliberately not a property of the profile model. Connection tests ask for a password and clear the input after the attempt. When connecting to a saved profile, the desktop optionally retrieves a remembered password from `ISecureCredentialStore`; the password prompt allows the user to replace it, keep it, or forget it after a successful connection. The password is never written to the JSON profile file. Removing a profile first commits the profile-file deletion and then attempts to remove its OS credential. If profile persistence fails, the credential is left intact. If the native vault deletion fails after the profile is removed, the UI warns that an orphaned vault entry may remain.

## Persistence

`JsonConnectionProfileRepository` stores profile metadata under the current user's application-data directory in `FirebirdStudio/connections.json`.

Writes use a temporary file in the same directory followed by a replace/move operation. On Unix-like systems, the application directory is restricted to owner read/write/execute and the profile file to owner read/write. Windows relies on the current user's application-data directory ACL inherited from the OS profile; explicit Windows ACL hardening remains to be reviewed.

The repository serializes operations within one process. It does not yet implement cross-process locking or concurrent multi-instance conflict resolution.

Malformed profile files fail with an error and are not silently overwritten. New profile properties have defaults so profiles created by earlier project builds remain readable when optional fields are absent.

## Connection testing

`FirebirdConnectionTester` first validates the profile. For remote profiles it then resolves the host and tests TCP reachability to the configured port before opening a fresh provider connection. For embedded profiles it verifies that the configured client library exists before attempting the provider connection. The report includes per-stage elapsed times, the resolved/reachable address where applicable, the Firebird server version on success, and sanitized exception details on failure. Connection pooling is disabled for this test.

The error result does not include the connection string, and the exact supplied password is redacted from provider error text if it appears there.

A connection test is not a persistent database session. The desktop session manager separately owns long-lived connections.

## Create a database

Open **File → Create database**. Choose **Use the active Firebird connection** to create with the current instance. The dialog displays its version. For TCP/IP, enter a path or alias on the server. For an embedded connection, choose an absolute local path.

The local file pickers for creating a database and registering a connection both accept `.fdb` and `.gdb`. When saving a new database through the picker, the default extension is `.fdb`.

Creation uses a separate provider operation with the selected credentials and rejects existing targets. The current connection stays open. If requested, the app saves a separate connection profile after creating the file.

On Windows x64, choose **Use embedded Firebird** and select a version to create a local database. This option is available with or without an active connection. The available Firebird releases are 2.5.9, 3.0.14, 4.0.7, and 5.0.4. A saved embedded profile records the chosen version. The connection editor also offers an external client library for existing installations.

In **File → Settings → Embedded Firebird**, **Download on demand** is the default and retrieves the engine when creating a database, testing its connection, or connecting. **Download all engines** installs the missing versions when Settings is saved. Downloaded engines are reused from the per-user cache under `%LOCALAPPDATA%\FirebirdStudio\engines`. Packages come from official Firebird releases and are checked against pinned sizes and SHA-256 digests before installation. [Firebird releases](https://github.com/FirebirdSQL/firebird/releases)

On Windows, engine downloads use the same TLS 1.2 configuration as application update downloads. The GitHub release downloads require HTTPS access to `github.com` and `release-assets.githubusercontent.com`.

Embedded connections use a separate provider load context for each native library so that version-specific capabilities can coexist. On Windows x64, the integration smoke test opened simultaneous connections to all four engines and verified the format of the created database files through `MON$DATABASE`. Firebird 2.5, 3.0, 4.0, and 5.0 reported ODS 11.2, 12.0, 13.0, and 13.1 respectively.

## Credential storage

`ISecureCredentialStore` is the application port for OS-backed secrets. `LatchkeySecureCredentialStore` implements it through Latchkey 0.1.0 and selects only the library's native `Auto` backend: Windows Credential Manager, macOS Keychain Services, or Linux freedesktop Secret Service (typically backed by GNOME Keyring or KWallet). The adapter does not configure Latchkey's plaintext file backend or any fallback.

Linux may have no Secret Service session in headless environments. When the native facility is unavailable, saving/retrieving credentials reports an error; the desktop still allows a manual one-session connection without persisting the password. Native integration tests on all supported OSes are still required. Latchkey 0.1.0 is an early-stage dependency and remains provisional pending those tests.

## Known gaps

- Native credential-store behavior has not yet been integration-tested on Windows, macOS, or Linux.
- No retry/backoff, connection health, or reconnect behavior exists yet.
- No cross-process profile file locking exists yet.
- Deterministic automated tests have been added for profile validation/persistence, provider connection-string mapping, credential adapter behavior with a fake `ILatchkey`, and session lifecycle with a fake provider connection. The [automated test guide](../../tests/README.md) describes this coverage and the remaining integration tests.
- Connection option compatibility with Firebird 2.5, 3, 4, and 5 still requires real-server integration tests.


## Active session lifecycle

The desktop can now open and close long-lived provider connections through `FirebirdSessionManager`. The manager owns provider connections behind an internal `IFirebirdProviderConnection` adapter, preventing provider types from leaking into Application or Core. It prevents a second active session for the same profile identifier, serializes connect/disconnect/dispose operations, and disposes active sessions when the main window closes. A failed explicit disconnect leaves the session visible so callers are not told it is closed when provider disposal failed. Connection tests use the same connection-string factory but force pooling off; active sessions honor the saved pooling options.

The session manager receives the password from the desktop prompt. The prompt can be prefilled from the OS credential store and offers an opt-in remember setting. The provider connection string necessarily holds the password in process memory while the connection is active; the OS credential store protects data at rest but does not protect against processes running as the same OS user.

The session abstraction exposes dedicated contracts for metadata reads, paged metadata reads, and SQL execution while keeping provider types out of Application and Core. It still does not expose a public raw provider connection. Unit tests do not connect to a real Firebird server; server-version-specific and native keyring integration tests remain required.

## Database availability

The Database Connections explorer and the selected database status display report availability independently of the app's connection status. A connected database is observed through `MON$DATABASE` when the session opens and when you choose **Connection → Refresh availability** or the refresh icon beside its status. To check a disconnected profile, use the same command and confirm its Firebird credentials. Studio reads a header through the Services API without opening a SQL session or changing stored credentials.

The display reports Normal, Multi-user, Single-user, Full shutdown, or Unknown. Hover over it to see the observation source and local timestamp. A verified observation becomes stale after five minutes, and an SQL observation becomes stale when its session ends. A failed read or an incomplete or unrecognized header displays Unknown. Saved profiles start at Unknown and are checked on demand.

## Administrative request coordination

An administrative request records the database target and requested mode in memory. While queued or running SQL, manual transactions, staged destructive changes, attachment changes, or auxiliary work are present, the request waits. SQL uses its existing per-editor queue and keeps one admission from enqueue through completion or removal. A manual transaction remains a blocker until its auxiliary attachment has finished cleanup. The coordinator neither resolves transactions nor cancels work or closes attachments.

When the target becomes eligible, the coordinator issues a confirmation tied to that request and eligibility period. Callers must obtain explicit approval for that confirmation. New work invalidates it even if the work finishes before the caller checks again. A change in observed availability also invalidates approval before execution. Reserving checks approval and blockers under the same lock that admits ordinary work. Competing requests cannot hold conflicting reservations. The first successful reservation takes precedence. Requests and ownership expire with the process.

### Execution ownership

The owner of a current reservation exchanges its confirmation for an opaque execution token in one atomic step. The same confirmation can start execution only once. Cancellation that wins before acquisition cancels the request and releases the reservation. Cancellation during execution records that cancellation was requested and leaves the target guarded. Observed availability changes still invalidate competing requests, while the executing request retains its ownership.

The internal preparation admission accepts only the active execution token and a matching database target. It admits one attachment-preparation step at a time and checks the step's target against other reservations and active work. Disposing that step releases only the preparation admission. It can be used for scoped attachment cleanup as the owner settles a cancelled or interrupted execution.

The owner records a Completed, Failed, or Unknown outcome while the request still holds execution ownership. After verifying that the operation can no longer affect the target, the owner explicitly releases it. Release requires a recorded outcome and completion of owned preparation work. Unknown can remain guarded indefinitely until safe release can be established. A stale, foreign, or fabricated token cannot record an outcome, admit preparation, or release the target.

Matching uses the configured database locator and endpoint, including existing loopback and embedded matching rules. Different profiles with matching locators coordinate together, and changing a profile's locator does not retarget an existing request. Firebird aliases, alternate DNS names, distinct server endpoints that expose the same physical database, and file aliases such as symlinks or mapped drives can escape matching. The coordinator sees local application work and observed mode changes. Other clients, dormant pooled or browser attachments, and external changes between observations still need provider-side verification before a later transition.

The reservation lock protects only memory and is released before any provider call. The existing manager-wide primary and browsing gates can still queue ordinary operations across independent profiles, particularly nonparallel SQL. Administrative requests and reservations do not hold those gates or add that contention.

### Administrative recovery journal

The journal stores a versioned JSON file under the user's application data at `FirebirdStudio/administrative-recovery.json`. It stores an immutable database locator and the operation's original and requested modes, UTC timestamps, phase, and observed result. Version 2 adds immutable identity evidence and can still read version 1 records. It can retain several unresolved operations. Loading unresolved records is a read of the journal. The captured destination remains valid as historical evidence after a profile is edited or removed. Credentials, profile identities, and confirmation and execution tokens are excluded.

Persist `Prepared` first. **Before submitting an administrative provider operation, persist `SubmissionPending` and require a successful result.** Abort submission on any persistence error or conflicting update. A crash with `SubmissionPending` on disk leaves open whether the server received the operation and whether it has finished. Resolving that record requires evidence of settlement as well as a fresh observation. `OutcomeVerified` records a known observed mode, which may differ from the requested mode. A verified operation can stay unresolved while restoration is pending. Record `Resolved` explicitly when the outstanding decision is settled. A later restoration submission needs its own durable intent.

Writes serialize read-modify-replace updates for each path in the process. A sidecar lock excludes competing .NET writers using the same path. Lock contention or an I/O error returns a storage failure. Updates compare the caller's expected record with the committed record to detect stale writes. Each write flushes a temporary file in the same directory before atomically replacing the journal. Readers use the committed file and ignore abandoned temporary files. Corrupt or unsupported journals return an explicit error and are preserved. The guarantee depends on the filesystem honoring atomic rename and advisory locking. The journal does not flush the parent directory, so sudden power loss can still affect rename durability. Resolved records remain in the file and are omitted from unresolved results.

### Administrative mode executor

The executor binds a fresh Services header preview to the request before approval. It acquires coordinator ownership and a scoped attachment-preparation admission, then locks the configured locator, resolved path and available GUID. The lock files are retained under `FirebirdStudio/administrative-target-locks`. Their open handles exclude cooperating processes sharing the same local app-data directory. Recognized loopback and embedded routes to the same absolute local path share a lock regardless of TCP port. Remote locks use the endpoint and server path or an available GUID. DNS aliases and file aliases may escape matching. A shared GUID can also serialize separate physical copies.

Under those locks the executor reloads the journal. A matching unresolved record in any phase or an unreadable journal prevents dispatch. A legacy unresolved alias without header evidence conservatively blocks its known endpoint. The executor checks the approved identity and mode, blocks matching active Studio sessions, and binds the resolved database path for attachment admission and provider dispatch. Direct-path access must be allowed by the server even when previewing via an alias. The coordinator then checks current ownership, blockers, approval invalidation and cancellation at the dispatch boundary. No user transaction is committed or rolled back, and idle Studio sessions must be closed explicitly.

Firebird handles moves toward maintenance through an attachment-draining shutdown and moves toward Normal through its online operation. The executor never requests a forced shutdown. After dispatch begins, user cancellation leaves the original provider call running under executor ownership. A definitive provider response, including Firebird's explicit non-forced shutdown rejection, is followed by a fresh Services observation of identity and mode. If the response is ambiguous, verification fails, or the outcome cannot be persisted, the journal retains the recovery obligation and ownership remains guarded in the current process. An observed mode or elapsed drain timeout establishes neither settlement nor permission to retry. Startup loads records without dispatching, retrying or restoring operations.
