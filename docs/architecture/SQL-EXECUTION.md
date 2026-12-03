# SQL execution and query history

## Current behavior

- Execute captures the SQL, its parameters, and the active connection session. Each editor runs its own FIFO queue. Different editors can execute concurrently, using temporary Firebird attachments when the primary connection is busy.
- Each editor displays its latest results and its SQL messages. The footer opens **SQL queues**, where you can cancel a single query, stop a tab's queue, or stop all queues. Stopping a queue requests cancellation of its active query and removes its pending requests.
- Catalog and table inspection use a separate Firebird attachment when the primary connection is busy. Firebird transaction locks and server load can still affect these reads.
- **Query → Execute** submits one statement through the Firebird ADO.NET provider. **Query → Execute SQL script** runs the selected text or the entire editor as a sequence of statements.
- In automatic mode, a provider transaction is opened for each statement. Successful execution commits it. Failures and cancellations trigger rollback.
- The first result set is displayed in a read-only TableView. At most 500 rows and approximately 2 million characters are materialized; one additional row is read only to determine whether the result was truncated.
- Text values are clipped to 4,000 characters in the preview. BLOB and ARRAY values are represented by placeholders to avoid eagerly materializing large values; other binary values are represented by a maximum 64-byte hexadecimal preview.
- Named parameters written as `:PARAMETER_NAME` are detected outside SQL string literals, quoted identifiers, and comments. Before execution, a dialog asks for each value and its type (Text, Integer, Decimal, Date, Time, Timestamp, Boolean, or NULL). Placeholders are normalized for the Firebird ADO.NET provider and values are bound as parameters; they are not interpolated into SQL text.
- The Cancel action requests cancellation through the provider token. The server/provider may take time to honor cancellation.
- The SQL editor can format the selected SQL text, or the full document when there is no selection, using Query → Format SQL (`Ctrl+Shift+F`). The formatter currently applies token-aware spacing and common DML/DDL clause layout; it is not a complete Firebird parser or lossless schema formatter. Review generated output, especially procedural DDL, before executing it. The table inspector displays its generated DDL directly. View sources use query-formatting rules, trigger and procedure sources use procedural formatting, and domain default and validation expressions retain their catalog text.
- Errors automatically select the Messages page and display a temporary footer notification. The log shows the latest 500 events, newest first, with a timestamp, severity, and summary. Select an entry to read and copy its details. Error entries retain exception types, stack traces, and inner exceptions. Individual details are capped at 30,000 characters. Successful SQL execution adds a success entry and switches from Messages to Results when Messages was selected.

## Persistent history

- The latest 250 submitted executions are stored in `query-history.json` under the application data directory.
- Both successful and failed/cancelled attempts are retained.
- The exact SQL text is stored so a double-click can restore it without changing whitespace or literals. Bound parameter values are not stored; restored parameterized queries prompt again before execution.
- Entries retain execution time, connection profile ID/name, outcome, and SQL text. Passwords and connection strings are not written by the history store.
- SQL literals may themselves contain sensitive values. The history is not a secret store; do not embed credentials or other secrets in SQL text.
- The file is written through a temporary file and atomically replaced. On Unix-like systems, directory/file permissions are restricted to the current user.

## Not yet supported

Multiple result sets, structured/editable result grids, and query plans remain future work. Real-server validation across Firebird 2.5, 3, 4, and 5 is part of this phase.


## Result presentation and table inspection

The Results tab shows the execution state and, when available, the row count and elapsed time. It marks the preview as partial when the result exceeds the row or aggregate data limit. The read-only grid uses columns generated from the provider result metadata. Click a column header to sort the loaded rows in ascending order. Click it again for descending order. Use `ORDER BY` in the SQL statement to order the full result on the server. The **First row** and **Last row** buttons select and scroll to the first or last loaded row in the current order. Resize columns to inspect long values. Use **Copy row** in the toolbar or a row's context menu to copy the preview values as tab-separated text. An empty result set still displays its column headers.

Table selection opens a table-inspection tab containing field/domain/type/nullability/position metadata, paged table data, constraint information, and a generated `CREATE TABLE` draft. The DDL is a convenience preview, not a lossless schema export: domain definitions, defaults, computed expressions, triggers, check constraints, collations, and other database objects are not all reconstructed. Review it before use.

The toolbar above the editor shows the active connection next to **Execute**, **Cancel**, and **Format SQL**. The output divider resizes Results and Messages while keeping room for the editor. SQL tabs and inspectors have distinct icons in a horizontally scrollable tab strip. Application, provider, and runtime versions are available in **Help → About Firebird Studio**.

F9 executes the selected SQL text by default. With no selection, it executes the editor document when it contains one statement. If multiple statements are present, select one to execute. To choose a different key, open **File → Settings**, select a key under **Execute SQL**, and save. **Restore default** selects F9 again. The selected shortcut appears in **Query → Execute** and on the toolbar. Query history can be docked to the right or moved into a tab alongside the SQL editor.

**File → Open SQL script** or **Ctrl+O** loads a file into a script tab with a distinct icon. Execute runs the selected part or the entire script in that tab. **Query → Execute SQL script** also runs a script written in a regular SQL tab. Scripts accept Firebird `SET TERM`, run as one item in the editor queue, and stop at the first error or cancellation. Messages shows the command and source line, and Results shows the final SQL statement's result or summary. Unsupported isql commands such as `INPUT` and `OUTPUT` are identified during preflight.

In automatic mode, each successful command is committed. Enable **Manual transaction** to share one transaction across SQL statements and scripts in the tab. **Commit** confirms its pending changes and **Rollback** reverts them. An error stops the script and leaves the open transaction for the user to resolve. Closing the tab, disconnecting its database, or exiting the app rolls back pending changes. Commit and Rollback close any open results cursor before resolving the transaction.

An automatic-mode script with `COMMIT [WORK]` or `ROLLBACK [WORK]` groups statements into transactions ending at those commands. A successful script commits its final group. An error or cancellation rolls back the open group and preserves earlier commits. In manual mode, use the toolbar to decide when to finish the transaction.

### Run an original file with Firebird isql

Set the full path to a compatible Firebird **isql** executable under **Settings → Connections**. Select the connection profile, then choose **Query → Execute file with isql** and select a local script. The utility opens its own connection using the selected profile. Disconnect an embedded profile in the Studio before running the file so the native engine can open the database. In particular, a Firebird 2.5 database needs a tool and client that can open its on-disk format.

The command runs in the editor queue, starting in the script folder so relative `INPUT` paths can resolve there. Native output and diagnostic output appear in **Messages**. The Studio reports the native exit code and uses the queue's cancellation action to terminate the process. The utility starts in stop-on-error mode. Its own script directives govern its execution and transactions.

The [internal SQL sample](../../scripts/examples/copan-dipjsai.sql) and [native isql sample](../../scripts/examples/copan-dipjsai-isql.sql) read a bounded sample from `DIPJSAI` on the Copan database. The native sample also uses `SET LIST`, `SET COUNT`, and `SET AUTODDL`.


## SQL autocomplete and table data browsing

- `Ctrl+Space` opens SQL completion for the active database. The first request loads and caches relation/column names, procedures, triggers, indexes, sequences, exceptions, functions, character sets, collations, and roles. The domain catalog is fetched separately only in a data-type context, and only after the user types a prefix; this avoids opening a completion popup containing thousands of domains when the prefix is empty. Refreshing metadata invalidates that profile's completion cache.
- Completion includes Firebird SQL keywords, common built-in functions and data types. It recognizes basic aliases declared after `FROM`, `JOIN`, `UPDATE`, `INTO`, and `REFERENCES`; typing `alias.` offers the columns of the resolved relation.
- Table/view data browsing fetches 200 rows per request using Firebird `ROWS` pagination. Primary-key columns are used for forward/backward keyset seeks when available, avoiding deep-offset scans. Without a primary key, the browser falls back to offset paging and row order is not guaranteed. This is separate from the SQL editor's query-result preview limits.


## SQL editor workspace and crash recovery

- Open SQL editor tabs, tab titles, query contents, and the active editor index are autosaved 700 ms after typing stops. `Ctrl+S` also writes the recovery snapshot immediately. Successful writes show a temporary centered footer confirmation (`Editor autosaved` or `Editor saved`).
- Recovery snapshots are stored in `sql-editor-recovery.json` under the application-data directory. Writes use a temporary file and atomic replacement; Unix permissions are restricted to the current user.
- When a recovery snapshot is found at startup, all saved editor tabs are restored and the Messages page displays a notification. Restored SQL is never executed automatically.
- Normal shutdown saves the latest workspace and retains it for the next launch. After an unexpected shutdown, the next launch restores the most recent saved snapshot.
- The recovery file contains SQL text and is local application data, not a secret store. Avoid embedding credentials or other secrets in SQL statements.
