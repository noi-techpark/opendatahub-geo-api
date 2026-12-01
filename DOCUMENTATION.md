<!--
SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>

SPDX-License-Identifier: CC0-1.0
-->

# Open Data Hub Geo API Documentation

## How PostGIS generates vector tiles

Here is the pipeline, step by step:

---

### 1. Define the tile boundary — `ST_MakeEnvelope` + `ST_Transform`

A map tile is just a rectangle. Given z/x/y you calculate `xmin, ymin, xmax, ymax` in Web Mercator (EPSG:3857), then transform it to match your data's SRID (4326 in your case).

```sql
ST_Transform(ST_MakeEnvelope(@xmin, @ymin, @xmax, @ymax, 3857), 4326)
```

This is your "cookie cutter" — everything outside gets ignored.

---

### 2. Spatial filter — `ST_Intersects`

```sql
WHERE ST_Intersects(gen_center_position, bounds.geom)
```

Cuts down 300k rows to only those whose geometry touches the tile rectangle. This is where the GiST index does its job.

---

### 3. Simplify geometry — `ST_Simplify` (tracks only)

```sql
ST_Simplify(geo, 0.0001)
```

Reduces the number of vertices in a line/polygon based on zoom level. At low zoom a track with 10,000 points gets reduced to ~50 — smaller data to send to the client.

---

### 4. Cluster points — `ST_ClusterDBSCAN` + `ST_SnapToGrid` + `ST_Centroid`

```sql
ST_ClusterDBSCAN(ST_Transform(geom, 3857), eps := tile_width_3857 / 512 * 12, minpoints := 1) OVER ()
                                      -- 1. merge markers overlapping on screen (< 12 px apart)
ST_SnapToGrid(center, tile_width / 32) -- 2. up to zoom 16: merge those groups on a grid
ST_Centroid(ST_Collect(geom))          -- place the marker at the center of the group
```

Clustering runs in two steps:

1. Markers closer than 12 px on screen (on a 512 px tile) would overlap, so they are always merged first. This step uses distance, so a grid line can't split two almost identical points into two overlapping markers.
2. Up to zoom 16, the groups from step 1 are merged further on a grid whose cell size shrinks as the zoom increases. From zoom 17 on, only overlapping markers stay merged.

Points with identical coordinates therefore stay one cluster at every zoom, because zooming in can never separate them. Clusters with up to 10 points carry a `members` property, so clients can list the points instead of zooming in.

---

### 5. Clip and scale to tile coordinates — `ST_AsMVTGeom`

```sql
ST_AsMVTGeom(geom, bounds.geom, 4096, 256, true)
```

Translates geographic coordinates (longitude/latitude) into **pixel coordinates** within a 4096×4096 tile grid. Also clips geometries that cross the tile edge. Without this the browser wouldn't know where to draw anything.

---

### 6. Encode as binary MVT — `ST_AsMVT`

```sql
SELECT ST_AsMVT(mvtgeom.*, 'typename', 4096, 'geom')
```

Takes all the clipped geometries + their properties and encodes everything into the **Mapbox Vector Tile binary format** (protobuf). This is the actual `.mvt` byte blob your API returns to the map client (Mapbox GL, MapLibre, etc.).

---

### The full pipeline

```
300k rows in DB
    │
    ▼ ST_Intersects + GiST index
~few hundred rows in this tile
    │
    ├─ points → ST_SnapToGrid → ST_Centroid → ST_AsMVTGeom
    └─ tracks → ST_Simplify              → ST_AsMVTGeom
    │
    ▼ ST_AsMVT
binary blob → HTTP response → MapLibre renders it
```

The key insight is that PostGIS does **all the heavy lifting server-side** — filtering, simplifying, clustering, encoding — so the client receives a tiny binary blob ready to render, not raw coordinates.

---

## Vector Tiles API

### Endpoints

| Method | URL | Description |
|--------|-----|-------------|
| `GET`  | `/api/tiles/{type}/{z}/{x}/{y}.pbf` | Fetch a single tile; filters passed as query string |
| `POST` | `/api/tiles/{type}/{z}/{x}/{y}.pbf` | Same as GET but the `idlist` is sent as a JSON array in the request body (useful for large ID lists) |
| `GET`  | `/api/tiles/health` | Health check — returns `{ status, timestamp }` |

The response is a binary **Mapbox Vector Tile (protobuf)** file with content-type `application/x-protobuf`. An empty tile returns HTTP `204 No Content`.

---

### URL path parameters

| Parameter | Type | Description |
|-----------|------|-------------|
| `type` | string | ODH data type (see [Supported types](#supported-types)) |
| `z` | int | Zoom level (0–22) |
| `x` | int | Tile X coordinate |
| `y` | int | Tile Y coordinate |

---

### Query parameters

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `source` | string | — | Filter by data source. Comma-separated for multiple values (e.g. `lts,idm`). Maps to `gen_source` column (or `origin` for timeseries, `source` for geoshape). |
| `tagfilter` | string | — | Filter by tags. Comma-separated OR logic — records matching **any** of the specified tags are returned (`gen_tags && ARRAY[...]`). |
| `idlist` | string | — | Comma-separated list of record IDs to include. On POST, sent as a JSON array in the body instead. |
| `jsonselector` | string | — | Dot-path fields from the `data` JSONB column to include in the tile properties. Comma-separated. See [jsonselector](#jsonselector). |
| `operationmode` | enum | `points` | Controls what geometry is rendered. See [Operation modes](#operation-modes). |
| `displaytracksonzoomlevel` | int | `12` | Minimum zoom level at which tracks are shown in `pointsandtracks` mode. Ignored for `tracks`-only mode (tracks always visible). Use with caution below zoom 11 — tile generation will be slow. |
| `enableclustering` | bool | `true` | When `true`, nearby points are merged into a single cluster marker (see [Cluster points](#4-cluster-points--st_clusterdbscan--st_snaptogrid--st_centroid)). The `cluster` property on the feature is `true` and `count` holds the number of merged points. Clusters of up to 10 points also have `members`, a JSON array of `{id, data}`. From zoom 17 on only overlapping points (< 12 px apart) stay clustered. When `false`, every point is returned on its own, including points with identical coordinates. |
| `begindate` | date | — | Only type `event`. Returns events whose event dates overlap the period starting at this date (`gen_eventdates && tsrange(begindate, enddate)`). Format `yyyy-MM-dd` or `yyyy-MM-ddTHH:mm`. |
| `enddate` | date | — | Only type `event`. Upper bound of the period; a date without time includes the whole day. Can be combined with `begindate` or used alone. |
| `active` | bool / `null` | `true` | Filter by active state (`gen_active = @active`). `active=null` returns active and inactive records (an empty `active=` keeps the default `true`). Silently ignored on types without a `gen_active` column (`tag`, `geoshape`, …). |
| `publishedon` | string | — | Filter by publication channel. Comma-separated OR logic — records published on **any** of the given channels are returned (`gen_publishedon && ARRAY[...]`). Returns `400` on types without a `gen_publishedon` column (`announcement`, `urbangreen`, `spatialdata`, `geoshape`, …). |

---

### Operation modes

The `operationmode` parameter controls which geometry types are rendered in the tile.

| Value | Points rendered | Tracks rendered | Notes |
|-------|----------------|-----------------|-------|
| `points` | yes | no | Default. Uses `gen_position` or `gen_center_position` column. Fast path — uses `CreateQueryRawSQLPointsOnly`. |
| `tracks` | no | yes | Uses the geometry column (`geo` / `geometry4326`). Tracks are only shown at zoom ≥ `displaytracksonzoomlevel`. |
| `pointsandtracks` | yes | yes | Combines both in a single query. Each feature carries a `geom_type` property (`"point"` or `"track"`) so the client can style them differently. |

For types that have both a center point and a full geometry (e.g. `spatialdata`, `announcement`, `urbangreen`), `pointsandtracks` lets you show a marker at low zoom and the full shape when zoomed in.

---

### jsonselector

By default each tile feature only contains `id` and a short name (`gen_shortname` or `name` for geoshapes). Use `jsonselector` to include additional fields from the `data` JSONB column.

Allowed top-level fields (prefix match, case-insensitive):

- `Shortname`
- `Source`
- `Active`
- `Detail`
- `ContactInfos`
- `Mapping`
- `StartTime`
- `EndTime`

Nested paths use dot notation. For keys that contain dots themselves, use bracket notation:

```
jsonselector=Detail.de.Title,Mapping['tirol.mapservices.eu'].id
```

Passing a field that does not start with one of the allowed prefixes returns `400 Bad Request`.

---

### Supported types

Each type maps to a PostgreSQL table and a pair of geometry columns.

| Type | Table | Point column | Track/shape column |
|------|-------|--------------|--------------------|
| `accommodation` | `accommodations` | `gen_position` | — |
| `accommodationroom` *(not supported)* | `accommodationrooms` | — | — |
| `event` | `events` | `gen_position` | — |
| `odhactivitypoi` | `smgpois` | `gen_position` | — |
| `measuringpoint` | `measuringpoints` | `gen_position` | — |
| `webcam` | `webcams` | `gen_position` | — |
| `article` *(not supported)* | `articles` | — | — |
| `venue` | `venues` | `gen_position` | — |
| `eventshort` *(not supported)* | `eventeuracnoi` | — | — |
| `experiencearea` *(not supported)* | `experienceareas` | — | — |
| `metaregion` | `metaregions` | `gen_position` | — |
| `region` | `regions` | `gen_position` | — |
| `tourismassociation` | `tvs` | `gen_position` | — |
| `municipality` | `municipalities` | `gen_position` | — |
| `district` | `districts` | `gen_position` | — |
| `skiarea` | `skiareas` | `gen_position` | — |
| `skiregion` | `skiregions` | `gen_position` | — |
| `area` *(deprecated)* | `areas` | — | — |
| `wineaward` *(not supported)* | `wines` | — | — |
| `odhtag` *(deprecated)* | `smgtags` | — | — |
| `publisher` *(not supported)* | `publishers` | — | — |
| `source` *(not supported)* | `sources` | — | — |
| `weatherhistory` *(not supported)* | `weatherdatahistory` | — | — |
| `odhmetadata` *(not supported)* | `metadata` | — | — |
| `tag` *(not supported)* | `tags` | — | — |
| `geoshape` | `geoshapes` | `gen_center_position` | `geometry4326` |
| `announcement` | `announcements` | `gen_center_position` | `geo` |
| `urbangreen` | `urbangreens` | `gen_center_position` | `geo` |
| `spatialdata` | `spatialdatas` | `gen_center_position` | `geo` |

Types with a track/shape column support `operationmode=tracks` and `operationmode=pointsandtracks`. All others only support `operationmode=points`; requesting tracks on them returns `400`.

The deprecated types `odhtag` and `area` return `400` with the message `type <type> is deprecated`.

Types without geometry (`accommodationroom`, `article`, `eventshort`, `experiencearea`, `wineaward`, `publisher`, `source`, `weatherhistory`, `odhmetadata`, `tag`) return `400` with the message `type <type> is not supported`.

Most types also enforce `gen_access_role @> ARRAY['ANONYMOUS']` — the exceptions are `geoshapes` and `spatialdatas`.

By default only active records are returned (`active=true`) on all types having a `gen_active` column, including `spatialdatas`.

---

### How it all works together

```
GET /api/tiles/odhactivitypoi/12/2178/1430.pbf
    ?source=lts
    &tagfilter=hiking
    &jsonselector=Detail.de.Title
    &operationmode=points
    &enableclustering=true
```

1. The controller resolves `odhactivitypoi` → table `smgpois`, point column `gen_position`.
2. Parameters are validated (zoom range, tile coordinates, jsonselector whitelist).
3. The service calculates the tile bounding box for z=12, x=2178, y=1430.
4. PostGIS filters rows with `ST_Intersects(gen_position, tile_bounds)` using the GiST index.
5. The `source=lts` filter adds `AND gen_source = 'lts'`.
6. The `tagfilter=hiking` filter adds `AND gen_tags @> ARRAY['hiking']`.
7. Overlapping points are merged, the rest is clustered on a grid, and everything is encoded as MVT with `Detail.de.Title` included in the feature properties.
8. The binary blob is returned to the map client.

---

## Generic layers

Generic layers load geometry from a GeoJSONSeq request body into geo-api's own PostGIS database. Keys are opaque strings of 1 to 128 characters matching `[a-z0-9.-]`, for example `sta-public-transport.gtfs-static`. geo-api does not read catalog tables or interpret dataset identifiers.

### Endpoints

| Method | URL | Description |
|--------|-----|-------------|
| `POST` | `/api/layers/{key}?version={version}` | Spool the GeoJSONSeq body and start a background ingest; returns `202 Accepted`, a status object and a `Location` header |
| `GET` | `/api/layers` | List the keys of the layers geo-api holds, sorted ascending and once each, as `{"keys": [...]}`; `{"keys": []}` when there are none. Requires the ingest token |
| `GET` | `/api/layers/{key}` | Read the latest ingest status; returns `404` for an unknown key |
| `DELETE` | `/api/layers/{key}` | Cancel an ingest and remove the layer and all its features; returns `204`, including for an unknown key |
| `GET` | `/api/tiles/layer/{key}/{z}/{x}/{y}.pbf` | Fetch a multi-layer MVT from the active version; returns `204` when empty or no version is active |
| `GET` | `/api/tiles/layers/{z}/{x}/{y}.pbf?keys={key},{key}` | Fetch one MVT merging the active versions of up to 100 keys; returns `204` when no key has features in the tile |
| `GET` | `/api/tiles/layer/{key}/filters` | The filterable attributes of the active version with their value counts; `404` for an unknown key |
| `GET` | `/api/tiles/layers/filters?keys={key},{key}` | The filterable attributes of several keys merged, as the merged tile applies them |

`POST`, `DELETE` and the layer list `GET /api/layers` require `Authorization: Bearer <GEO_INGEST_TOKEN>`. The other reads are anonymous. Missing or incorrect credentials return `401`. An instance started with `GEO_INGEST_ENABLED=false` does not serve these routes: they answer `404` with a problem saying so. A deployment that splits tile instances from ingest instances therefore needs its own route for `POST`, `DELETE` and `GET` of the list on `/api/layers` to the ingest instances; the other reads and tiles may go to any instance. Invalid keys, a missing or invalid `version`, an invalid `filters` declaration, an empty ingest body and invalid tile parameters return `400`; an ingest body with another `Content-Type` returns `415`; an ingest body over `GEO_INGEST_MAX_BODY_BYTES` returns `413`. Ingest errors are `application/problem+json` (RFC 9457).

### Ingest request

```http
POST /api/layers/sta-public-transport.gtfs-static?version=snapshot-123
Authorization: Bearer <GEO_INGEST_TOKEN>
Content-Type: application/geo+json-seq
Transfer-Encoding: chunked

<GeoJSONSeq, streamed>
```

`version` is a required query parameter: a non-empty string of at most 256 printable characters, for example the profile or job id that produced the layer. The body is UTF-8 GeoJSONSeq in EPSG:4326 with `Content-Type: application/geo+json-seq` (a `charset` parameter, if present, must be `utf-8`). It holds one GeoJSON Feature per line; RFC 8142 record separators (`RS`, byte `0x1e`) are accepted but optional. Blank lines are ignored. Each feature requires a string or numeric `id`, a non-null geometry, and a non-empty `properties.layer` naming its MVT layer:

```json
{"type":"Feature","id":"stop-1","properties":{"layer":"stops","name":"Central","route_id":"R1"},"geometry":{"type":"Point","coordinates":[11.35,46.5]}}
{"type":"Feature","id":"shape-1","properties":{"layer":"shapes","route_id":"R1"},"geometry":{"type":"LineString","coordinates":[[11.34,46.5],[11.36,46.5]]}}
```

All properties except `layer` are stored as JSONB. A line, so a feature, may be at most `GEO_INGEST_MAX_LINE_BYTES` long (default 64 MiB); a longer one fails the load with the line number, and the loader never holds more of it than that. IDs must be unique within each MVT layer in a load. Duplicate IDs, malformed features and unparseable geometries fail the entire load. A zero-byte body is rejected with `400`; a body containing only blank lines or record separators is a valid ready layer with zero features, null bounds and no MVT layers. Use `DELETE` to remove a layer.

With curl:

```bash
curl -X POST "http://localhost:8090/api/layers/sta-public-transport.gtfs-static?version=snapshot-123" \
  -H "Authorization: Bearer $GEO_INGEST_TOKEN" -H "Content-Type: application/geo+json-seq" \
  -T shapes.geojsonseq
```

The request is answered once the whole body has been written to a spool file on local disk (`GEO_INGEST_SPOOL_DIR`); the body is copied in 80 KiB chunks and never held in memory. The token, key, version and content type are checked before any byte is read; a declared `Content-Length` over the limit is rejected up front, a chunked body as soon as it crosses the limit. If the client disconnects or the body exceeds the limit, the spool file is deleted and the layer is left untouched: no status change, the active version keeps serving tiles. After `202`, the background loader reads the spool file and inserts in batches of 256 features or approximately 1 MiB of geometry/properties, whichever comes first, so memory use is bounded by the batch plus the largest feature. The spool file is deleted before the load is recorded as `ready` or `failed`, and leftover spool files are removed at startup. A load times out after `GEO_INGEST_LOAD_TIMEOUT_SECONDS` (default one hour).

An instance runs at most `GEO_INGEST_MAX_LOADS` loads at once (default 2) and holds at most `GEO_INGEST_MAX_QUEUED` more (default 8) waiting for one of them. A request beyond that waits, before any byte of its body is read, until a load of the instance ends, so the spool never holds more than (loads + queued) bodies.

The body limit applies to this endpoint only (Kestrel's per-request `MaxRequestBodySize`); every other endpoint keeps the server default. Clients streaming large layers must use a request timeout long enough to upload the whole body; a reverse proxy in front of geo-api must allow the same body size and not buffer the request.

### Layer filters

An ingest may declare which properties of its features a map can filter on, with the query parameter `filters`:

```http
POST /api/layers/sta-public-transport.gtfs-static?version=snapshot-123&filters=route_short_name:enum:shapes,wheelchair_boarding:enum:stops
```

`filters` is a comma-separated list of `name:type[:layer]`. `name` is a property (`[A-Za-z0-9_]`, at most 64 characters); `type` is `bool` (values `true` and `false`), `enum` (any value) or `set` (the property is a JSON array of distinct strings, such as tags); `layer` limits the attribute to the features of one MVT layer, and an entry without it covers every layer of the version. Repeat an entry for several layers. At most 32 entries, 16 names and 4,096 characters; one name has one type; `layer` itself cannot be declared, since it names the MVT layer and is not stored as a property. A malformed list is a `400` before the body is read. The declaration travels in the URL rather than in the body so that the body stays plain GeoJSONSeq and is checked before any byte is spooled.

The declaration belongs to the version: it is stored with the loading request and becomes the active one when the version is published. In the same transaction geo-api counts, for every declared attribute, the features of its layers per value of the property (as text: `true`/`false` for a boolean, a number as written); a feature without the property is not counted. A `set` is counted per element, so its counts add up to more than its features, and a feature with an empty array counts nowhere. A feature whose `set` property is not an array of strings, repeats an element, has more than `GEO_INGEST_SET_MAX_ELEMENTS` elements (default 64) or an element longer than `GEO_INGEST_SET_MAX_ELEMENT_LENGTH` UTF-16 code units (default and maximum 256, the longest listed value) fails the load, with the feature, the attribute and the reason in the status `error`; `null` counts as absent. `bool` and `enum` properties are not checked. A version loaded without `filters`, and every layer loaded before filters existed, has none.

```http
GET /api/tiles/layer/timeseries.parking/filters
```

```json
{"filters":[
  {"name":"active","type":"bool","values":[{"value":"true","count":812},{"value":"false","count":40}],"other":0},
  {"name":"origin","type":"enum","values":[{"value":"A22","count":610},{"value":"FAMAS","count":242}],"other":0}
]}
```

Attributes are listed by name, values most frequent first (equal counts by value in byte order), at most 200; `other` counts the features (for a `set`, the elements) of the further values, of values longer than 256 characters and, for `bool`, of values that are not `true` or `false`. The ranking runs in the database at publication, so only the listed values leave it. `GET /api/tiles/layers/filters?keys=…` merges the filters of several keys: counts of the same name and value add up, the 200 most frequent are kept, and an attribute is `bool` only when every key declaring it says so. A `set` merges only with a `set`: an attribute declared `set` by one key and `bool` or `enum` by another is left out of the merged list. Once any key has `other` above 0, the merged counts are lower bounds: a value outside one key's 200 is missing from its sum. Both reads are public and sit under `/api/tiles/` like the tiles.

The tile endpoints, single and merged, take `filter`:

```http
GET /api/tiles/layer/timeseries.parking/10/544/362.pbf?filter=origin%3AA22%7CFAMAS%3Bactive%3Atrue
```

`filter` is `name:value|value;name:value` (here `origin:A22|FAMAS;active:true`): the values of one name are alternatives (a `set` passes when it holds any of them: `tags:hiking|cycling`), clauses of different names must all hold. Inside a value, `\` escapes `\`, `|`, `;` and `:` (`origin:B\:2` is the value `B:2`); any other escape is a `400`. The parameter is percent-encoded as any query value. A clause applies to the features of the layers whose version declared the name; features of other layers, or of keys that do not declare it, are not filtered by it. A name that no requested version declares, a name declared `set` by one requested key and otherwise by another, a value other than `true`/`false` for a `bool`, a repeated name, more than 16 clauses, more than 100 values in a clause, more than 4,096 characters or a control character are a `400`. A value nobody has is accepted (an `enum` takes any value) and gives a tile without the features it narrows; such tiles are cached like any other, within `GEO_TILE_CACHE_MAX_BYTES`.

The filter is part of the query that selects the tile's features, before the grid clustering, so `count`, `counts` and `members` only see the features that pass. It is a JSONB expression (`props ->> name = ANY(values)`, for a `set` `props -> name ?| values`) evaluated on the rows the GiST index finds in the tile, so it adds no index and narrows everything after it: on 25,000 points spread over two degrees, a zoom 6 tile that renders 14,250 points in 85 ms renders the 722 of two `origin` values in 12 ms, and zoom 12 tiles stay under 3 ms with or without a filter. Counting at publication is one grouped scan per version: on 250,000 points with three declared attributes (one of 5,000 distinct values) the swap takes 750 ms instead of 285 ms. The filter, in a canonical form (clauses by name, values sorted and deduplicated), is part of the tile cache key.

### Layer status and version swaps

```json
{
  "key": "sta-public-transport.gtfs-static",
  "version": "snapshot-123",
  "status": "ready",
  "featureCount": 2,
  "bounds": [11.34, 46.5, 11.36, 46.5],
  "layers": ["shapes", "stops"],
  "error": null
}
```

`status` is `loading`, `ready` or `failed`. `version` identifies the latest requested load. During a replacement load, `featureCount`, `bounds` and `layers` continue to describe the active version. A first load has zero features, null bounds and an empty layer list until publication. Errors appear in `error` when a load fails; the previous active version remains available as tiles.

A successful load publishes its features and metadata atomically, deleting previous generations in the same transaction. Ingest is idempotent per key and version: repeating a request with the same key, version and body yields the same ready layer. The repeat reloads into an independent internal generation, so a retry after a failed or interrupted load needs no special handling. Concurrent requests for a key replace and cancel the earlier load; a superseded job cannot publish over the newer request or resurrect a deleted key. Several geo-api instances may share one geo database, also during a rolling restart. A loading version records which instance loads it and when that instance last renewed it: every batch renews it, and each instance renews all its loads, queued ones included, every quarter of `GEO_INGEST_STALE_SECONDS` (default 120). A load nobody renewed for that long is taken as interrupted: whichever instance notices first, at its start or periodically, marks it `failed` and removes its features, and its batches and swap can no longer write. A starting instance therefore leaves the running loads of other instances alone and only cleans loads whose instance stopped; the active version remains available throughout. A request for a key being loaded by another instance supersedes that load, which stops at its next batch. The spool directory belongs to one instance: the instance holds a lock file in it (`.instance.lock`) while it runs, and a second instance pointed at the same directory does not start.

During a rolling deploy the old and the new instances run side by side. A starting instance runs the pending migrations (see below), then cleans only loads nobody renewed; the loads of the old instances keep running. An old instance that is stopped gracefully cancels its loads and records them `failed` ("Ingest cancelled or timed out."), so the client must post them again; one that is killed leaves its loads `loading` until they are stale, then any instance fails them and removes their features. The active version of every key serves tiles throughout. Loads already running when migration `003` is applied are counted as renewed at that moment, so instances of the previous release, which do not renew, keep them for one stale period.

### Layer tiles

```http
GET /api/tiles/layer/sta-public-transport.gtfs-static/14/8708/5795.pbf?operationmode=pointsandtracks&jsonselector=name,route_id
```

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `operationmode` | enum | `points` | `points`, `tracks` or `pointsandtracks`, using the same geometry pipeline as type-based tiles |
| `enableclustering` | bool | `true` | Cluster points on a grid inside each MVT layer; see [Layer clustering](#layer-clustering) |
| `clusterradius` | int | `50` | 10 to 200. Size of the clusters, as MapLibre's `clusterRadius` in 1/512 of a tile; larger values give fewer, larger clusters |
| `clustermaxzoom` | int | `16` | 0 to 24. Highest zoom that clusters points on the grid; above it only points with identical coordinates stay merged |
| `displaytracksonzoomlevel` | int | `12` | Minimum zoom for lines/polygons in `pointsandtracks`; `tracks` renders them from zoom 0 |
| `jsonselector` | string | — | Comma-separated property paths; supports dot and bracket notation, e.g. `name,Mapping['provider.example'].id` |
| `filter` | string | — | Keep only features whose declared attributes have the given values, before clustering; see [Layer filters](#layer-filters) |

Tile coordinates use zoom 0–24; `displaytracksonzoomlevel` accepts 0–22. The single-key tile is the merged tile of one key without the `key` and `counts` properties: both endpoints validate the same parameters, answer `400` as `application/problem+json` and serve `application/vnd.mapbox-vector-tile`. Points and multipoints are clustered; lines and polygons are simplified with `ST_Simplify` (`ST_SimplifyPreserveTopology` for areas) by a tolerance that follows the zoom: 4 units of the 4096 grid (half a pixel of a 512 px tile) at the tile's centre latitude, in degrees, never below 0.000002° (about 0.2 m), and a shape that simplifies to nothing is left out (`TileSimplification`). A line/polygon does not create an additional point marker. Clustering is isolated per MVT layer, with the existing `count`, `cluster`, and `members` properties. Each feature has its original `id`; `data` contains the selected properties as JSON text, or the feature's `name` property without a selector; a feature without `name` has no `data` then. geo-api gives no other property a meaning: a layer whose title has another name is read with `jsonselector`.

Generic selectors can select any property, using alphanumeric/underscore path segments and bracketed keys containing dots. The prefix allowlist of the content-type endpoints continues to apply only to the existing type endpoints. Other type-specific filters (`source`, `tagfilter`, `active`, `publishedon`, `idlist`, dates) do not apply to generic layers.

### Layer clustering

```sql
floor((lon + 180) / 360 * 2^zoom * cells_per_tile)            -- cell column in the Web Mercator world grid
floor((0.5 - ln((1 + sin(lat)) / (1 - sin(lat))) / 4π) * 2^zoom * cells_per_tile)   -- cell row
WHERE floor(cell_x / cells_per_tile) = tile_x AND floor(cell_y / cells_per_tile) = tile_y   -- the tile owns its cells
GROUP BY cell_x, cell_y                                       -- count, mean position, keys: no `data` is read
ST_MakePoint(AVG(lon), AVG(lat))                              -- the marker sits at the mean position of its members
```

Up to `clustermaxzoom` (default 16) every point falls into a cell of a grid laid over the world, and the query works in three steps:

1. **Own.** A tile keeps only the points whose cell lies in it (half-open: a cell belongs to exactly one tile). A point on a shared tile edge is therefore counted by one tile, never two, and the counts of adjacent tiles add up to the points. The scan box is a hair wider than the tile so that no edge point is lost to rounding.
2. **Aggregate per cell.** One aggregate over the owned points (per cell and key on the merged endpoint, so the key list and `counts` come from tiny rows) yields, per cell, `count`, the mean position and the keys. It does not carry `data`, so whatever sort or hash the planner picks works on slim rows and its cost does not grow with the size of the properties.
3. **Small cells, straight from the points.** Cells of up to 10 points are aggregated once more from the owned points, in one aggregate that yields their `count`, position, key, `counts`, `members` and (for one point) `data`; they are not joined to the per-cell aggregate, because that join degrades to a nested loop that repeats the aggregate once per cell. Cells above 10 points come from step 2 and never touch their properties. The output is ordered by `id` (then key and position), so equal requests list their features in the same order.

A cell holding one point returns that point unchanged. The grid has a whole number of cells per tile edge, so no cell spans two tiles: a point falls in the same cell whichever tile asks, and the tile that holds the cell owns it. Tiles of the same request settings therefore never double-count a point; tiles requested with different `clusterradius` or `clustermaxzoom` use different grids and do not line up with each other. Every point inside the tile is counted: clustered layer tiles have no per-tile scan limit.

A MultiPoint is reduced to its centroid: it is one point of one cluster (count 1), drawn at the centroid and owned by the tile that holds the centroid, even when none of its parts lies in that tile.

The cell size derives from `clusterradius` (default 50), which has the meaning of MapLibre's `clusterRadius` (1/512 of a tile) so that the defaults reproduce the density of the Open Data Hub databrowser map. A greedy radius-R clusterer leaves about one cluster per (1.7 R)² pixels of populated map (measured against supercluster on 16,000 accommodations at zoom 6 to 12), so a tile has `round(512 / (1.7 R))` cells per edge: 6 for the default, 30 for radius 10, 2 for radius 200.

Above `clustermaxzoom` there is no grid. Only points with identical coordinates stay merged, since zooming in can never separate them; all other points are returned on their own. Ownership by tile applies there too. The scan box is clamped to the Web Mercator world, and points on the world's outer edge (longitude ±180, latitude at the Web Mercator limit) belong to the outermost cell, so the tiles of zoom 0 and 1 and the first and last tile column keep their points.

### Merged layer tiles

```http
GET /api/tiles/layers/14/8708/5795.pbf?keys=sta-public-transport.gtfs-static,sta-public-transport.netex&operationmode=pointsandtracks
```

One tile over several keys, for a client that shows the layers of several keys as one map source. The endpoint is stateless: nothing is registered, and every request reads the active version of each key in one SQL statement, so all keys are seen in the same database snapshot.

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `keys` | string | — | Required. 1 to 100 comma-separated keys of 1 to 128 characters matching `[a-z0-9.-]`, without blanks or empty entries; duplicates are ignored |
| `operationmode` | enum | `points` | As for single-key layer tiles |
| `enableclustering` | bool | `true` | As for single-key layer tiles; clusters span all keys of an MVT layer |
| `clusterradius` | int | `50` | As for single-key layer tiles |
| `clustermaxzoom` | int | `16` | As for single-key layer tiles |
| `displaytracksonzoomlevel` | int | `12` | As for single-key layer tiles |
| `jsonselector` | string | — | As for single-key layer tiles, applied to the features of every key and to cluster `members` |
| `filter` | string | — | As for single-key layer tiles; a name must be declared by at least one key, and narrows only the keys and layers that declare it |

- Features of every key are merged per layer name: the tile holds exactly one MVT layer per distinct name (MVT forbids repeated names), so points of different keys cluster together.
- Every feature carries the properties of the single-key endpoint plus `key`, its layer key. A cluster's `key` is the sorted, comma-separated list of the distinct keys of its members (a single key when they all share one); each entry of its `members` (clusters of up to 10 points) is `{"id", "key", "data"}`. IDs are unique only within a key, so `id` together with `key` identifies a feature.
- Every cluster (`count` above 1) also carries `counts`: the number of its members per key, as a JSON object in a string property (an MVT property cannot be nested), for example `"{\"accommodation.accommodations\":237,\"parking.stations\":63}"`. Its keys are exactly the keys named in the cluster's `key` and its values add up to `count`, also when all members share one key. A single feature has no `counts`, and the single-key endpoint never sends it. `counts` is computed in the same grid `GROUP BY` pass as `count`, from a sub-aggregate per cell and key; it adds no query per tile and does not change which `members` are listed. Its length is bounded: a key is at most 128 characters and a tile lists at most 100 keys, so `counts` is at most 100 × (128 + 2 quotes + 1 colon + 19 digits of a 64-bit count) + 99 commas + 2 braces = **15,101 characters** (about 13,300 with single-digit counts, 14,200 with ten-digit counts). A single feature and a single-key cluster stay far below that. The request line of the merged endpoint is the tighter limit in practice: Kestrel's default of 8 KiB admits about 63 keys of 128 characters.
- Unknown keys, keys whose first load is still running or failed, and keys without features in the tile are skipped; a layer still loading a replacement serves its active version. When no key contributes a feature the response is `204`.
- `data` holds the properties selected by `jsonselector` as JSON text, or the feature's `name` property without a selector. An invalid selector returns `400`.
- Without clustering, the per-tile point limits (5,000 below zoom 8, 10,000 below zoom 12) apply to each merged MVT layer, not to each key. Clustered tiles count every point.
- Rendered layer tiles are kept in memory for `GEO_TILE_CACHE_SECONDS` (default 60, `0` disables) up to `GEO_TILE_CACHE_MAX_BYTES` (default 64 MiB). The cache key is a SHA-256 of the active version of every key and the settings that shape the tile, so a version swap is never served from a tile of the previous version and a list of 100 keys costs 64 characters. Each entry is accounted as its tile, its key and a fixed overhead of 256 bytes, so the limit bounds the real memory; empty tiles are cached too. Settings that cannot change a tile share an entry: `clusterradius` counts only as the resulting cells per tile, `clustermaxzoom` only as whether the tile's zoom is on the grid, `displaytracksonzoomlevel` only in `pointsandtracks` mode. Requests that miss the same entry at the same time share one render; it is cancelled, and its database query with it, only when the last caller waiting for it gives up. Tile connections run with `jit=off`: the queries are short, their row estimates trigger a JIT compilation that costs more than the query and cannot be cancelled while it runs. The setting travels as the `options` startup parameter (`-c jit=off`) of every connection geo-api opens; PgBouncer rejects an unknown startup parameter unless `ignore_startup_parameters` lists `options` (or set `jit = off` for the database or role and drop the parameter from the pooler path). At most `GEO_TILE_RENDER_CONCURRENCY` renders query the database at once (default 8, never more than the connection pool size minus 2; it does not depend on the CPU count of the geo-api pod, because the work happens in the database); the others wait for a slot, and a request abandoned while waiting never starts.
- Tile coordinates use zoom 0–24. Invalid keys or tile parameters return `400` as `application/problem+json`. Tiles are served as `application/vnd.mapbox-vector-tile`.

### Database and configuration

Use `PG_CONNECTION` for geo-api's own database, or the standard .NET `ConnectionStrings__PostgreSQL` environment variable. The variables below are read once at startup and validated: an invalid value, or a missing `GEO_INGEST_TOKEN` while ingest is enabled, stops the start with the name of the variable.

| Variable | Default | Description |
|----------|---------|-------------|
| `GEO_INGEST_ENABLED` | `true` | Whether this instance serves ingests and deletes; `false` serves tiles only, needs no token and answers `404` to writes |
| `GEO_INGEST_TOKEN` | — | Bearer token for `POST` and `DELETE` on `/api/layers/{key}` and `GET /api/layers`; required while ingest is enabled |
| `GEO_INGEST_MAX_BODY_BYTES` | `2147483648` (2 GiB) | Largest accepted ingest body |
| `GEO_INGEST_SPOOL_DIR` | `<temp>/geo-api-ingest` | Directory for spooled ingest bodies, claimed by one instance with a lock file; needs free space for (loads + queued) bodies and must be writable by the service user |
| `GEO_INGEST_MAX_LINE_BYTES` | `67108864` (64 MiB) | Longest line, so feature, of an ingest body |
| `GEO_INGEST_MAX_LOADS` | `2` | Loads of this instance writing to the database at once |
| `GEO_INGEST_MAX_QUEUED` | `8` | Accepted loads waiting for a load slot; further requests wait before their body is read |
| `GEO_INGEST_LOAD_TIMEOUT_SECONDS` | `3600` | Longest load, from its start to its swap |
| `GEO_INGEST_STALE_SECONDS` | `120` | A load not renewed for this long is failed and cleaned by any instance |
| `GEO_TILE_CACHE_SECONDS` | `60` | Lifetime of a cached layer tile; `0` disables the cache |
| `GEO_TILE_CACHE_MAX_BYTES` | `67108864` (64 MiB) | Size of the layer tile cache |
| `GEO_TILE_RENDER_CONCURRENCY` | `8` | Layer tile renders in the database at once, at most the pool size minus 2 | The database user needs permission to enable PostGIS and create tables/indexes on first startup.

The scripts in `VectorTilesApi/Migrations/` are embedded in the service and applied in name order at startup inside one transaction with an advisory lock and a `lock_timeout` of 3 s: a migration that needs a table lock held by running tile reads gives up after 3 s, so that reads queued behind it are not stalled, and is retried every 2 s, up to 40 times; each is recorded in `layer_migration` and never runs again, so a restart takes no table lock (even `ADD COLUMN IF NOT EXISTS` would take an exclusive one). The cleaning of interrupted loads runs afterwards, in the background. A database migrated before `layer_migration` existed runs `001_layers.sql` once more, which is idempotent: `001_layers.sql` creates `layer`, `layer_feature`, the version/layer/ID primary key and a GiST geometry index; `002_layer_filters.sql` adds the filter declaration and value counts to `layer`, empty for existing layers; `003_layer_loader.sql` adds the loading instance and its last renewal, giving loads already running one stale period. There is no separate migration command. Startup requires a reachable database.

The root `Dockerfile` (also available at `VectorTilesApi/Dockerfile` for existing build configurations) builds with the .NET 9 SDK and runs on the .NET 9 ASP.NET runtime as the runtime image's unprivileged user. It exposes port `8090` through `ASPNETCORE_URLS=http://+:8090`; deployments can override this environment variable.
