# SQL execution and query history

## Current behavior

- Execute captures the SQL, its parameters, and the active connection session. Each editor runs its own FIFO queue. Different editors can execute concurrently, using temporary Firebird attachments when the primary connection is busy.
- Each editor displays its latest results and its SQL messages. The footer opens **SQL queues**, where you can cancel a single query, stop a tab's queue, or stop all queues. Stopping a queue requests cancellation of its active query and removes its pending requests.
- Catalog and table inspection use a separate Firebird attachment when the primary connection is busy. Firebird transaction locks and server load can still affect these reads.
- **Query → Execute** submits one statement through the Firebird ADO.NET provider. **Query → Execute SQL script** runs the selected text or the entire editor as a sequence of statements.
- In automatic mode, a provider transaction is opened for each statement. Successful execution commits it. Failures and cancellations trigger rollback.
- A standalone query can be paged in Results. The default is 500 rows per page and can be changed under **File → Settings → SQL Editor**. The preview also has a data-size limit of approximately 2 million characters. Scripts expose each row-returning command's result preview in a result selector.
- Text values are clipped to 4,000 characters in the grid preview. Double-click a BLOB cell to load its preview on demand. ARRAY values are shown as placeholders. Other binary values have a hexadecimal preview of up to 64 bytes.
- Named parameters written as `:PARAMETER_NAME` are detected outside SQL string literals, quoted identifiers, and comments. Before execution, a dialog asks for each value and its type (Text, Integer, Decimal, Date, Time, Timestamp, Boolean, or NULL). Placeholders are normalized for the Firebird ADO.NET provider and values are bound as parameters; they are not interpolated into SQL text.
- The Cancel action requests cancellation through the provider token. The server/provider may take time to honor cancellation.
- Use **Query → Format SQL** (`Ctrl+Shift+F`) to format the selection or the whole document. Under **File → Settings → SQL Editor**, use the default layout or set a custom query template, indentation, wrapping, and semicolon handling. The formatter applies layout rules to nested queries. Review generated output, especially procedural DDL, before executing it. The table inspector displays its generated DDL directly. View sources use query formatting, trigger and procedure sources use procedural formatting, and domain default and validation expressions retain their catalog text.
- Errors select Messages and display a temporary footer notification. The log keeps the latest 500 events with a timestamp, severity, and summary. Select an entry to view its details. Exceptions with an identified diagnostic show it first, with **Full exception** collapsed by default. **Copy** includes the full retained details, capped at 30,000 characters.

## Persistent history

- The latest 250 submitted executions are stored in `query-history.json` under the application data directory.
- Both successful and failed/cancelled attempts are retained.
- The exact SQL text is stored so a double-click can restore it without changing whitespace or literals. Bound parameter values are not stored; restored parameterized queries prompt again before execution. Query History defaults to the active editor. **All history** includes other tabs and older entries without an editor identity. Clearing history applies to the selected scope. Editor identities survive rename and workspace recovery.
- Entries retain execution time, connection profile ID/name, outcome, and SQL text. Passwords and connection strings are not written by the history store.
- SQL literals may themselves contain sensitive values. The history is not a secret store; do not embed credentials or other secrets in SQL text.
- The file is written through a temporary file and atomically replaced. On Unix-like systems, directory/file permissions are restricted to the current user.

## Bookmarks and snippets

Use **Query → Query bookmarks** and **Query → SQL snippets** to save or browse SQL. Give an entry a shortcut keyword and type `/keyword` in the editor to find and insert it through completion.


## Result presentation and table inspection

The Results tab shows execution status, row information, and elapsed time. Click a column header to sort the loaded rows. Use `ORDER BY` to order the full result on the server. **First row** and **Last row** navigate the loaded page. **Copy row** copies tab-separated preview values. An empty result set still displays its column headers. Use **Execution plan** when the provider returns a plan.

SQL result filters apply to the current page. Use a SQL `WHERE` clause to filter the full result on the server. **Export page** writes the displayed rows to CSV, XLSX, XLS, or tab-separated text. When the BLOB content is still accessible, export loads it as needed. If the BLOB can no longer be read, rerun the query or reload the table page before exporting.

For eligible single-table queries that include the primary-key columns, the row context menu offers **Edit row…** and a staged delete action. Confirm the deletion in the pending approval banner with **Commit deletion**, or roll it back. Failed deletion operations roll back and open the error in Messages. See the [table inspector guide](METADATA-EXPLORER.md#editing-user-tables) for the equivalent table workflow.

Table selection opens a table-inspection tab containing field/domain/type/nullability/position metadata, paged table data, constraint information, and a generated `CREATE TABLE` draft. The DDL is a convenience preview, not a lossless schema export: domain definitions, defaults, computed expressions, triggers, check constraints, collations, and other database objects are not all reconstructed. Review it before use.

The toolbar above the editor shows the active connection next to **Execute**, **Cancel**, and **Format SQL**. The output divider resizes Results and Messages while keeping room for the editor. SQL tabs and inspectors have distinct icons in a horizontally scrollable tab strip. Application, provider, and runtime versions are available in **Help → About Firebird Studio**.

In a regular SQL tab, F9 executes the selected statement or a document containing one statement. Choose a different key under **File → Settings → SQL Editor → Keyboard shortcuts**. **Restore default** selects F9 again. The selected shortcut appears in **Query → Execute** and on the toolbar. Query history can be docked to the right or moved into a tab alongside the SQL editor.

**File → Open SQL script** or **Ctrl+O** loads a file into a script tab. Execute runs the selected part or the whole script in that tab. **Query → Execute SQL script** also runs a script written in a regular SQL tab. Scripts accept Firebird `SET TERM`, run as one item in the editor queue, and stop at the first error or cancellation. Messages shows command progress and source lines. Use the result selector to switch between row-returning commands in a completed script. Preflight identifies unsupported isql commands such as `INPUT` and `OUTPUT`.

In automatic mode, each successful command is committed. Enable **Manual transaction** to share one transaction across SQL statements and scripts in the tab. **Commit** confirms its pending changes and **Rollback** reverts them. An error stops the script and leaves the open transaction for the user to resolve. Closing the tab, disconnecting its database, or exiting the app rolls back pending changes. Commit and Rollback close any open results cursor before resolving the transaction.

An automatic-mode script with `COMMIT [WORK]` or `ROLLBACK [WORK]` groups statements into transactions ending at those commands. A successful script commits its final group. An error or cancellation rolls back the open group and preserves earlier commits. In manual mode, use the toolbar to decide when to finish the transaction.

**Query → Execute SQL files in batch** opens multiple files on the selected connection. Reorder the files and mark each file's success prerequisites. Every prerequisite must appear earlier in the order. The editor checks the scripts and collects parameter values before queuing any of them. The queue runs one file at a time in the current tab's transaction mode. Failure or cancellation skips dependent files and leaves independent files eligible to run. Messages identifies each file and explains skipped entries. In manual mode, successful execution leaves changes pending until Commit.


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
