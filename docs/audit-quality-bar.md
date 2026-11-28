# Audit against the quality bar

- Date: 2026-11-28, branch `feat/layer-ingest`, scope `git diff origin/main...HEAD` only (layer
  ingest, layer tiles, layer filters, migrations). Older code is judged only where the branch
  extends it.
- Bar: the "Quality bar" section of the catalog's `CLAUDE.md`; its §6 by analogy (C#). Designs:
  catalog ADRs 0009, 0029, 0040.
- Method: every added source file was read; tests were sampled. Nothing was built or run.
- References in the findings point to the audited commit `27b5fa1`; each **Resolution** names the files that
  replace them, relative to `VectorTilesApi/` (tests: `VectorTilesApi.Tests/`).

## Verdict

**The bar is not met.** Behaviour is careful (one-snapshot tile reads, generation swap, shared
renders, bounded cache) and the comments explain the hard parts. The structure does not hold up:
one class does six jobs, the layer tile SQL is made by text replacement on the legacy query
builder, filter types are literals spread over C# and SQL, and ingest assumes one replica without
saying so. Paths below are relative to `VectorTilesApi/`.

## High

### 1. `LayerStore` is a god class

`Services/LayerStore.cs` (576 lines) holds the migration runner (`:85-130`), the ingest writes
(`:132-223`, `:315-336`), filter counting and merging (`:228-313`), tile lookup, filter binding and
cache keys (`:338-431`), a tile cache with single-flight renders (`:436-496`), a render gate with
its counters (`:58-83`, `:498-516`) and render SQL assembly (`:518-569`). It is a concrete
singleton (`Program.cs:46`) that both controllers and the ingest service depend on, so no part can
be replaced or tested alone.

**Fix.** Split by responsibility: `LayerMigrator`, `LayerRepository` (status and ingest writes),
`LayerFilterRepository`, `TileCache` (cache and single-flight, no SQL), `RenderGate`,
`LayerTileRenderer`. Controllers take the two or three they use. Interfaces only for `TileCache`
and the renderer, the real test seams.

**Resolution.** Fixed. `LayerStore.cs` is gone; `Services/Layers/` holds `LayerMigrator`, `LayerRepository`,
`LayerFilterStore`, `TileCache`, `RenderGate`, `LayerTileRenderer`, `LayerTiles`, `LayerTileQuery` and
`LayerClusterQuery`, registered by `LayerServiceCollectionExtensions`. Controllers take what they use. No
interfaces: no part has a second implementation, and tests build the real parts (`PostgisApiFactory.NewTiles`).

### 2. The layer tile query is built by text surgery on the legacy builder

- `Services/LayerTileQuery.cs:69`: `query.Replace("WITH bounds AS (", layerSource)`;
  `Services/LayerStore.cs:524,549`: `.Replace("@mvt_layer", "names.name")`. `Replace` is silent
  when the text is absent: a reformat of the legacy query yields invalid or unfiltered SQL.
- `LayerTileQuery.cs:66-68` calls the legacy `GetQuery` with 18 positional arguments, six of them
  placeholders. The branch added two flags to it (`Services/VectorTileService.cs:210,212`
  `withKey`, `unlimitedWhenClustering`), threaded through three more methods (`:273,380,471`).
- The layer builders are public statics on `partial class VectorTileService`
  (`LayerTileQuery.cs:10`), coupling the layer path to the legacy service.

**Fix.** Extract the shared pipeline (bounds, points, cluster CTEs, tracks, MVT encode) into a
`TileQueryBuilder` that takes a `TileSource`: the source CTE, the MVT layer expression, whether
rows carry a key, the point limit policy. The legacy path and the two layer paths each build a
`TileSource`. No `Replace`, and the two flags become properties of the source.

**Resolution.** Fixed differently from the proposal: the legacy builder is back to `origin/main`
(`Services/VectorTileService.cs`, `Controllers/VectorTilesController.cs`, `Services/IVectorTileService.cs`), flags
included, and the layer SQL is its own composition (`Services/Layers/LayerTileQuery.cs`, `LayerClusterQuery.cs`), one
function per CTE, no `Replace`. Shared with the legacy path only through `Services/JsonSelector.cs`,
`Services/WebMercator.cs` and `Services/TileContent.cs`. The legacy tiles of `ExampleTileTests` and 380 more requests
were compared byte for byte with `origin/main`: identical.

### 3. Ingest assumes a single replica and is unbounded

- `LayerStore.cs:110-115`: every start marks **all** `loading` rows failed and deletes every
  feature of a non-active generation. A second replica or a rolling restart destroys the load
  another instance is running.
- `Services/LayerIngestService.cs:16-18,56-58`: supersede and cancel live in an in-process
  dictionary; the spool is a local directory wiped at start (`Services/LayerSpool.cs:37-42`).
- `LayerIngestService.cs:15,89-93`: the queue is unbounded and every queued load starts at once,
  so concurrent loads and spool disk (2 GiB each, `LayerSpool.cs:15`) have no bound.

**Fix.** Either enforce the constraint (one replica, `Recreate` strategy, stated in `README.md`,
checked by a session advisory lock at start) or make it replica-safe: `owner` and `heartbeat_at`
on `layer`, cleanup limited to this instance's rows or stale heartbeats. In both cases bound the
work: a bounded channel and `GEO_INGEST_MAX_LOADS` slots, 503 with `Retry-After` when full.

**Resolution.** Fixed, replica-safe. `Migrations/003_layer_loader.sql` adds `loader` and `heartbeat_at`;
`Services/Layers/LayerRepository.cs` renews per batch and per instance, fails only loads not renewed for
`GEO_INGEST_STALE_SECONDS` and removes orphaned generations by an index skip scan, at start and periodically
(`LayerIngestService.MaintainAsync`). Loads are bounded by `GEO_INGEST_MAX_LOADS` and `GEO_INGEST_MAX_QUEUED`; a
request beyond them waits before its body is read (no 503: the catalog contract lists none on ingest). The spool
directory is claimed with a lock file (`LayerSpool.Claim`). Tests: `LayerReplicaIntegrationTests`.

## Medium

### 4. Filter types are literals in six places

`bool` and `enum` appear in two regexes that must stay equal (`Models/LayerFilters.cs:41,44`), the
count SQL (`LayerStore.cs:241`), the clause check (`:396-398`), `Summarize` (`LayerFilters.cs:99`)
and the merge rule (`LayerStore.cs:309`). Layer filters are a named extension point of the bar; a
third type (a range, a date) edits all six.

**Fix.** One `LayerFilterType` declaration per type (name, listable rule in C# and SQL, clause
validation, merge rule) in a registry; the regex and the OpenAPI pattern derive from its names.

**Resolution.** Fixed. `Models/LayerFilterType.cs` declares `bool` and `enum` once: C# and SQL value rule, merge
rule, the name alternation of the declaration regex (`Models/LayerFilters.cs`).

### 5. Single-key and merged paths are duplicated, with drift

- `LayerStore.GetTileAsync` / `GetMergedTileAsync` (`:338-364`) and `RenderTileAsync` /
  `RenderMergedTileAsync` (`:518-569`) differ in one `FROM` clause; each takes 11 parameters.
- `Controllers/LayerTilesController.cs` `Get` (`:27-55`) and `GetMerged` (`:106-143`) repeat
  validation and error handling and already disagree: max zoom 22 against 24 (`:33`, `:17`),
  `BadRequest(string)` against `Problem(...)` (`:36`, `:123`), `"application/x-protobuf"` against
  `MvtMediaType` (`:44`, `:132`), `StatusCode(500, string)` against a problem (`:53`, `:141`).

**Fix.** A `TileRequest` record with one `Validate()` returning a problem detail. The single-key
endpoint is the merged one with one key and another source (finding 2). One media type, one error
shape.

**Resolution.** Fixed. `Services/Layers/TileRequest.cs` validates both endpoints; `Controllers/LayerTilesController.cs`
serves both through one handler, zoom 0–24, `application/vnd.mapbox-vector-tile`, every error problem+json. One SQL
statement serves both, `TagsKeys` deciding `key` and `counts`.

### 6. Configuration is read ad hoc and not validated at start

- `LayerStore.cs:37-54`, `LayerSpool.cs:26-33` and `Controllers/LayersController.cs:104` read
  `IConfiguration` by string key. `GEO_INGEST_TOKEN` is read per request: when missing, the service
  starts and answers 401 to every ingest.
- Outside configuration: ingest timeout 1 h (`LayerIngestService.cs:119`), cleanup 30 s (`:138`),
  batch 256 features or 1 MiB (`:174`), pool headroom 2 (`LayerStore.cs:54`), advisory lock id
  (`:94`).

**Fix.** One `LayerOptions` bound with `ValidateOnStart()` (token required, positive limits),
holding the timeout and batch size too. The token check moves to an authorization policy, so the
two actions carry `[Authorize(Policy = "ingest")]` instead of calling `IsAuthorized()`.

**Resolution.** Fixed. `Services/Layers/LayerOptions.cs` reads every variable once, validated at start
(`ValidateOnStart`); a missing token stops the start while `GEO_INGEST_ENABLED` is true. The token check is
`Services/Layers/IngestTokenFilter.cs` (an authorization filter; `404` when ingest is disabled). Timeout, line limit and
loads are configuration; batch size and cleanup timeout stay named constants of `LayerIngestService`.

### 7. A content-model default in the generic layer path

`Services/LayerTileQuery.cs:64`: without `jsonselector` the tile carries
`COALESCE(data->>'name', data->>'Shortname')`. `Shortname` is a field of the Open Data Hub content
model; geo-api knows layer keys, not datasets (ADR 0009).

**Fix.** Default to `data->>'name'`; the flow that needs `Shortname` writes `name` in its
`geo.features` spec (ADR 0029), or the client passes `jsonselector`.

**Resolution.** Fixed as proposed: without `jsonselector`, `data` is `name` only (`LayerTileQuery.Data`).

### 8. Tests assert SQL text and synchronise by delay

- `VectorTilesApi.Tests/LayerTileQueryTests.cs:20-28` asserts substrings of the generated SQL
  (`"GROUP BY cell_x, cell_y"`, `"@mvt_layer"`, `"LIMIT CASE"`), pinning the implementation and
  the placeholder finding 2 removes.
- `VectorTilesApi.Tests/LayerClusterIntegrationTests.cs:788` waits 50 ms, then assumes both
  requests joined one render.

**Fix.** Move those cases to the integration tests, which already decode real tiles
(`PostgisApiFactory`, `MvtReader`). Wait on `store.InFlightRenders == 1` with a deadline.

**Resolution.** Fixed. `LayerTileQueryTests.cs` is replaced by `LayerTileRequestTests.cs` (validation) and decoded-tile
integration tests; waits go through `TestWait` (condition with deadline), e.g. `TileCache.Waiters == 2`.

## Low

- **Statuses are strings**: `'loading'`, `'ready'`, `'failed'` are literals on five lines of
  `LayerStore.cs`, and `LayerStatus.Status` is a `string` (`Models/LayerModels.cs:9`).
- **Two error styles**: parsers return `(value, error)` (`LayerFilters.cs:50,139`); filter binding
  throws `LayerFilterException` from the store (`LayerStore.cs:395`).
- **Migrations**: scripts run once by ledger yet use `IF NOT EXISTS` (`Migrations/001`, `002`)
  without saying it adopts older databases; `CREATE EXTENSION postgis` needs a privileged role;
  `layer_feature.version` repeats what `generation` identifies.
- **`Services/GeoJsonSequenceParser.cs:20`** reads a whole line into a string; bound its length.
- **Naming and calibration**: `Services/ClusterOptions.cs:10` writes "OpenDataHub" (rule 14), and
  `:21-22` calibrates on "16k accommodations"; fine as a measurement note.
- **The key pattern** is a literal in six messages (`LayersController.cs:38,76,87`,
  `LayerTilesController.cs:68,86,119`) beside `LayerKey`.

**Resolutions of the lows.**
- Statuses: `Models/LayerModels.cs` `LayerState`, and the SQL uses its names.
- Error styles: filter binding returns its error (`LayerTiles.Bind`); `LayerFilterException` is gone.
- Migrations: `001` states that `IF NOT EXISTS` adopts older databases; `LayerMigrator` runs with a 3 s
  `lock_timeout` and retries. `CREATE EXTENSION` and `layer_feature.version` are unchanged.
- `Services/GeoJsonSequenceParser.cs` reads bytes and caps a line at `GEO_INGEST_MAX_LINE_BYTES` (64 MiB).
- `Services/ClusterOptions.cs` writes Open Data Hub and keeps the calibration as a measurement note.
- The key rule is `LayerKey.Rule` and `LayerKey.ListRule`.

## What already meets the bar

- One statement per tile keeps the generation and every MVT layer on one snapshot; the swap, the
  filter counts and the removal of the old generation are one transaction.
- Filters are declared by the flow, never inferred, as ADR 0040 asks.
- No swallowed errors, no `TODO`, no debug output; bodies are streamed to disk; comments say why.
