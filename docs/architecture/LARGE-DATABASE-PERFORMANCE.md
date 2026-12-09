# Large database performance baseline

Launch Firebird Studio with `FIREBIRD_STUDIO_PERFORMANCE=1`. Completed operations add a **Performance** entry to **Messages**. The entries contain workload sizes and timings. They can be copied from the message details.

On Windows with a source checkout:

```powershell
$env:FIREBIRD_STUDIO_PERFORMANCE = '1'
dotnet run -c Release --project src/FirebirdStudio.Desktop/FirebirdStudio.Desktop.csproj
```

From an extracted Linux package:

```bash
FIREBIRD_STUDIO_PERFORMANCE=1 ./FirebirdStudio.Desktop
```

## Workload

Record the build or commit, OS, Firebird version, connection mode, and the category totals displayed in **Database Objects**. Use the same database, connection settings, and workload for later comparisons.

1. Start Firebird Studio and connect. Capture the **Initial catalog load** entry and note how soon the tree becomes usable. The initial entry includes the catalog counts and the first page of each category.
2. Expand a category with thousands of objects and scroll to its last entry. Verify that the complete category is available and that navigation stays responsive.
3. Search for a term that matches many objects. Capture the **Catalog search** entry. Repeat with a category filter and record the number of matches.
4. Open a wide table, select its **Data** tab, and move to the next page. Capture both **Table data page** entries.
5. With **Results** visible, run the same read-only SQL query that returns many rows and columns. Capture the **SQL results** entry and note any pause before the grid is usable.

Repeat the same steps at least once in the same process to distinguish the first attempt from a warmed-up run. Keep the first and repeated measurements with the test environment.

For a slow query with a single result, such as a count on a large table, check that the footer shows the query's start time and updates its elapsed time while you switch between **Results** and **Messages**. Capture the **SQL results** entry after it finishes. Repeat once using **Cancel Query** to check that the interface remains usable while cancellation completes.

While a slow read is active, open a table inspector and check whether its fields and first page appear. Submit two statements in a second SQL editor and verify they run in order while the first editor is still active. Switch between editors to check their results and messages. Open **SQL queues** from the footer and exercise cancellation of one request, a tab's queue, and all queues. The moving segment in the footer shows activity.

## Read the measurements

- **Data wait** is the app-side time awaiting the session operation, including queuing, the provider, network, and receipt of the data. **UI and other work** is the remainder, including applying items and yielding to the dispatcher after the update.
- **Resident memory** is the local Firebird Studio process working set at the start and end and the highest observed sample. Samples run about every 100 ms while the measurement is active.
- **Estimated peak dispatcher delay** is the largest observed sampling gap beyond 100 ms. It includes scheduling delays and is best read alongside the observed interaction.
- **SQL results** measures the preview received and shown. Firebird Studio reports when the row or data limit was reached.
