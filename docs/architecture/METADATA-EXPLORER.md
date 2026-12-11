# Metadata explorer and table inspector

## Catalog scope

The explorer reads the following object categories from the active Firebird session:

- Tables, including global temporary tables
- System tables
- Views
- Stored procedures
- Triggers
- Indexes
- Domains
- Generators and sequences
- Stored functions and legacy UDFs
- A version-aware reference list of built-in functions

The metadata tree is a read-only inventory. User tables can be edited in their inspector, and user SQL runs through the [SQL editor](SQL-EXECUTION.md).

## Catalog sources

| Category | Catalog | Important filter/details |
|---|---|---|
| Tables | `RDB$RELATIONS` | `RDB$VIEW_BLR IS NULL`; `RDB$SYSTEM_FLAG` is zero or null |
| System tables | `RDB$RELATIONS` | `RDB$VIEW_BLR IS NULL`; `RDB$SYSTEM_FLAG` is nonzero |
| Views | `RDB$RELATIONS` | `RDB$VIEW_BLR IS NOT NULL`; `RDB$SYSTEM_FLAG` is zero or null |
| Procedures | `RDB$PROCEDURES` | `RDB$SYSTEM_FLAG` is zero or null; input/output parameter counts and source |
| Procedure parameters | `RDB$PROCEDURE_PARAMETERS` | Direction, position, domain, nullability and default source; joined to `RDB$FIELDS` for type details |
| Triggers | `RDB$TRIGGERS` | `RDB$SYSTEM_FLAG` is zero or null; relation, trigger type and inactive flag |
| Indexes | `RDB$INDICES` | `RDB$SYSTEM_FLAG` is zero or null; relation, segment count, uniqueness and inactive flag |
| Domains | `RDB$FIELDS` | `RDB$SYSTEM_FLAG` is zero or null; field type, byte length and scale |
| Generators | `RDB$GENERATORS` | User-defined sequences |
| Stored functions and UDFs | `RDB$FUNCTIONS` | User-defined routines, grouped by whether they are legacy external functions |
| Table constraints | `RDB$RELATION_CONSTRAINTS` | Constraint type, relation and supporting index |
| Foreign-key details | `RDB$REF_CONSTRAINTS` | Referenced unique/primary constraint and update/delete rules |
| Key columns | `RDB$INDEX_SEGMENTS` | Ordered local and referenced key columns |

Table/view classification by `RDB$VIEW_BLR` and user-object filtering by `RDB$SYSTEM_FLAG` are documented in the Firebird 2.5 language reference. The selected catalog tables and columns are present in the Firebird 2.5 system-table reference. This documentation review is not a substitute for integration tests against each supported server release.

## Expandable metadata tree

- The desktop groups discovered objects under expandable categories.
- Category labels show the total from the Firebird catalog, including zero for empty categories. Connecting or refreshing recalculates the totals with the same filters used for browsing. Each category still loads its children in pages of up to 200 objects.
- Expanding **Tables** reveals individual user tables; expanding a table reveals its columns and a nested **Constraints** group.
- **System tables** has a red label in both desktop themes. Its entries also appear in red in general search and can be isolated with the **System tables** filter. The table inspector displays columns and read-only data for these entries. Firebird manages their definitions.
- Column details are read from `RDB$RELATION_FIELDS` joined to `RDB$FIELDS`: domain name, field type/subtype codes, byte length, character length, numeric precision, scale, character set, nullability, and ordinal position.
- Constraint details are read from `RDB$RELATION_CONSTRAINTS`, with foreign-key relationships and referential actions from `RDB$REF_CONSTRAINTS`.
- Primary-key, unique-key, and foreign-key key columns are read from `RDB$INDEX_SEGMENTS`. Foreign-key segments are paired by position with the referenced primary/unique index segments, allowing the tree to show local-to-referenced column mappings.
- Constraint nodes show type, supporting index, referenced table, referential actions, and CHECK source where available. Column metadata shows whether NULL is allowed.
- Standalone index nodes show ordered segments, key positions, and catalog selectivity. Expression indexes show their catalog expression when available.
- Stored procedures expand to an input/output parameter group and a source node. Parameter metadata includes direction, position, domain, field type/subtype, byte length, scale, nullability, and declared default source when present. Procedure source is read from `RDB$PROCEDURE_SOURCE` as text; external procedures may have no source text.
- The order of top-level object categories can be changed from the Organize menu. Only the selected category moves; its child objects remain attached. Category order is persisted in the local application settings file.
- The application theme can be toggled between light and dark. The selected theme is persisted in the same settings file.
- In **File → Settings → Appearance**, choose the light or dark theme to edit its accent, SQL selection background, and SQL selection text. Open the color swatch beside each field to pick a shade from the palette or fine-tune it in the color spectrum. You can also type a hexadecimal value. The fields and preview update as you edit. Both the accent against the theme surface and the selection text against its background require a contrast ratio of at least 4.5:1. **Restore theme defaults** resets the palette being edited. Saving retains overrides for both themes and applies the colors for the active theme.
- In **File → Settings → General → Language**, choose **English** or **Português (Brasil)**. Save and restart to apply the language. New installations and existing settings without a language use English. The Brazilian Portuguese resource file supplies fallback strings. History and message timestamps follow the interface locale. SQL, database identifiers, and provider diagnostics retain their original text.
- Initial refresh creates the category nodes and fetches the first 200 objects for every category immediately after connecting (or when manually refreshing). Each catalog page fetch runs on a worker thread; only the resulting page is applied to the UI thread in small chunks that yield to the UI message loop. The status area reports category-by-category progress and warns that large catalogs may take some time, while the window remains responsive. Further pages are fetched automatically as the user scrolls to the end of the currently loaded objects. Pages append to the existing observable child collection, preserving the category node and its current selection.
- Open a table or view in its own inspector tab to see fields, data, constraints, and source or generated DDL. Data is fetched in 200-row pages. Primary keys enable keyset paging. Tables without primary keys use offset paging with no guaranteed row order. Filters on the **Data** tab apply before paging. **Export page** exports the displayed page.
- The generated `CREATE TABLE` draft covers common column types, character sets, and key constraints. Review it alongside domain definitions, expressions, triggers, and other dependent objects before reusing it.
- The top-level application actions are organized in File, Connection, Query, and View menus. Query history can be docked on the right or moved into a tab beside the SQL editor.
- The metadata pane has a row splitter so its height can be adjusted independently of the connection list.

## Session and execution behavior

- Metadata is read through the already-open session for the selected profile.
- The metadata call is serialized with connect/disconnect/dispose operations by the session manager.
- Catalog commands and reader iteration use asynchronous provider APIs and accept a cancellation token. Desktop metadata page retrieval is additionally dispatched to a worker thread because provider internals may still perform synchronous work; UI collection updates remain on the UI thread and yield between groups of 25 objects.
- The desktop initially refreshes metadata after a successful connection and provides a manual Refresh action.
- Switching selected profiles clears the displayed list to avoid presenting one database's metadata under another profile.

## Known limitations

- Table columns and constraints, standalone indexes, stored-procedure parameters and source, and trigger source load on demand. Domain validation and default expressions retain their catalog text.
- Firebird 3+ packaged procedures are not yet disambiguated by package name in the display model. When duplicate procedure names are detected, parameter/source children are deliberately withheld rather than attached to the wrong procedure.
- Exceptions, roles, character sets, collations, packages, and privileges are outside the current tree. Some are available through SQL completion or schema comparison.
- The table inspector displays the generated draft with indentation set by the DDL builder. Views format the catalog query, and triggers and procedures format the catalog source using procedural indentation. The formatter preserves quoted identifiers, literals, and comments in the covered cases. These previews are for inspection.
- The TCP/IP integration fixture covers table listing, search, columns, and table DDL on Firebird 2.5, 3, 4, and 5. See the [compatibility matrix](FIREBIRD-COMPATIBILITY.md) for wider catalog coverage.
- The metadata tree is an expandable inventory, not a metadata editor. Categories expand to objects; tables expand to columns and constraints; key constraints expand to their key columns; indexes expand to ordered segments; procedures expand to parameters and source. Table inspection is provided in a separate tab.
- Each fetch is limited to 200 objects. As the end of the loaded list enters view, scrolling fetches and appends more objects without manual pagination controls. Table/view details are loaded on selection rather than during refresh.


## Lazy category loading

Connecting or manually refreshing fetches the first page (up to 200 objects) for every category. Progress is shown while each category is loaded, with an explicit notice that large catalogs may take some time. As the final currently loaded object approaches the visible scroll area, the next 200 rows are fetched and appended to the existing category collection; the category selection is not replaced or closed. No Load next/previous controls are shown. Page size bounds each UI materialization, not the number of discoverable objects. Selecting a table/view loads its columns and constraints, plus view source for views; selecting an index, procedure, or trigger loads its segments, parameters/source, or source respectively.

## Editing user tables

In the **Data** tab, right-click a row and choose **Edit row…** to update a table with a primary key. The editor checks the row for conflicting changes before saving. Row deletion is staged and requires **Commit deletion** in the pending approval banner. **Rollback transaction** cancels the pending deletion. Views and system tables remain read-only in their inspectors.

Use **Alter table…** to change columns and constraints in **Visual** or **SQL editor** mode. From the **Fields** tab, use **Edit field…** for an existing column or **Drop column…** to stage its removal. A staged column drop requires **Apply schema change** and can be cancelled with **Discard**. If a staged deletion fails, Messages opens with the Firebird error.

## Comparing schemas

Connect to the source and target databases, then choose **Connection → Compare schemas**. Review the difference list, source and target definitions, and generated **Migration SQL**. The comparison covers tables and columns, constraints, views, stored procedures, triggers, generators, exceptions, and standalone indexes. Some differences require manual work when the app cannot generate supported SQL or resolve a dependency. Review those entries separately.

Apply the generated migration to the target in one transaction. The comparison shows progress and timing, and refreshes the differences after applying the migration. Use this workflow for schema changes. Data comparison and synchronization are separate roadmap items.
