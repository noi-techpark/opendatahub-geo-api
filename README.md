<!--
SPDX-FileCopyrightText: NOI Techpark <digital@noi.bz.it>

SPDX-License-Identifier: CC0-1.0
-->

# Open Data Hub Geo Api

A .NET Core 9 Web API that serves Mapbox Vector Tiles (MVT) from PostGIS using ST_AsMVT. Server Side Clustering is supported.

## Prerequisites

- .NET 9 SDK
- PostgreSQL with PostGIS extension
- Visual Studio Code

## Setup

### 1. Database Setup

Create your PostgreSQL database with PostGIS:

```sql
-- Create database
CREATE DATABASE your_database;

-- Connect to the database and enable PostGIS
\c your_database
CREATE EXTENSION IF NOT EXISTS postgis;

-- Create your table
CREATE TABLE your_table (
    id VARCHAR(255) PRIMARY KEY,
    data JSONB,
    geo GEOMETRY(Geometry, 4326)  -- Adjust SRID as needed
);

-- Create a spatial index for better performance
CREATE INDEX idx_your_table_geo ON your_table USING GIST(geo);

-- Example: Insert some sample data
INSERT INTO your_table (id, data, geo) VALUES
(
    'point-1',
    '{"name": "Sample Point", "type": "landmark"}'::jsonb,
    ST_SetSRID(ST_MakePoint(-122.4194, 37.7749), 4326)
),
(
    'point-2',
    '{"name": "Another Point", "type": "restaurant"}'::jsonb,
    ST_SetSRID(ST_MakePoint(-122.4094, 37.7849), 4326)
);
```

### 2. Configure Connection String

Edit `appsettings.json` with your PostgreSQL connection details:

```json
{
  "ConnectionStrings": {
    "PostgreSQL": "Host=localhost;Port=5432;Database=your_database;Username=your_username;Password=your_password"
  }
}
```

### 3. Restore and Build

```bash
cd VectorTilesApi
dotnet restore
dotnet build
```

### 4. Run the API

```bash
dotnet run
```

The API will start at `http://localhost:5023` (or `https://localhost:5023`).

### 5. Run with Docker

Copy the `.env.example` file and rename to `.env`  
Insert the Connection String

```bash
cd VectorTilesApi
docker compose build
docker compose up -d
```

The API will start at `http://localhost:5023`.

## Usage

### API Endpoints

#### Health Check
```
GET /api/tiles/health
```

#### Get Vector Tile
```
GET /api/tiles/{tableName}/{z}/{x}/{y}.pbf
```

Currently the Open Data Hub Content Api is fully supported

Parameters:
- `type`: Name of the Open Data Hub data type (_Meta.Type) 

Supported types are (`accommodation`,`odhactivitypoi`,`event`,`spatialdata`,`geoshape`)
Support for type (`timeseries`) currently disabled (wip)

- `z`: Zoom level (0-22)
- `x`: Tile X coordinate
- `y`: Tile Y coordinate

Optional Parameters
- `idlist`: Separator "," pass Ids to filter on
- `source`: Separator "," Filter by one or more sources
- `tagfilter`: `tag1,tag2` or `or(tag1,tag2)` matches any of the tags, `and(tag1,tag2)` matches all of them (same syntax as the Open Data Hub Content Api, combining and/or is not supported)
- `jsonselector`: Include more data into the Vector Tiles (by standard Id and where possible a name is included)
- `active`: Filter by active state `true`/`false`, `null` returns active and inactive (default `true`), ignored on types without Active field
- `publishedon`: Separator "," Filter by publication channel (e.g. `idm-marketplace`), any of the channels matches

Example:
```
http://localhost:5000/api/tiles/your_table/14/2621/6333.pbf
```

```
POST /api/tiles/{tableName}/{z}/{x}/{y}.pbf
```

If the passed IDs are to large for a GET Request they can be passed as POST Body (json string List).

### Operation Mode Parameters

#### `operationmode`

**Type:** `string`  
**Default:** `points`

Controls what geometry is rendered in the vector tile. Accepted values:

| Value | Description |
|---|---|
| `points` | Renders points only |
| `tracks` | Renders tracks only |
| `pointsandtracks` | Renders both points and tracks |

---

#### `clusterpoints`

**Type:** `bool`  
**Default:** `true`  
**Applies to:** `points`, `pointsandtracks`

When `true`, nearby points are clustered into a single circle with a count label at lower zoom levels. Above `clustermaxzoom` (default 16) points are rendered individually; only points with identical coordinates stay merged.

---

#### `clusterradius` and `clustermaxzoom`

**Type:** `int`  
**Default:** `50` (10 to 200) and `16` (0 to 24)  
**Applies to:** all tile endpoints when clustering is enabled

`clusterradius` has the meaning of MapLibre's `clusterRadius` (1/512 of a tile): larger values give fewer, larger clusters. `clustermaxzoom` is the highest zoom level that clusters points. The defaults match the OpenDataHub databrowser map.

---

#### `displaytracksonzoomlevel`

**Type:** `int`  
**Default:** `12`  
**Applies to:** `tracks`, `pointsandtracks`

The minimum zoom level at which tracks become visible. Below this zoom level tracks are not rendered regardless of `operationmode`.

Tracks are progressively simplified at lower zoom levels to improve performance:

| Zoom level | Simplification tolerance |
|---|---|
| < 14 | 0.0001° (~11m) |
| 14–15 | 0.00005° (~5m) |
| ≥ 16 | 0.00001° (~1m) |

---

#### Behaviour Matrix

| `operationmode` | Points rendered | Tracks rendered | Clustering applies |
|---|---|---|---|
| `points` | ✅ | ❌ | if `clusterpoints = true` |
| `tracks` | ❌ | ✅ from `displaytracksonzoomlevel` | ❌ |
| `pointsandtracks` | ✅ | ✅ from `displaytracksonzoomlevel` | if `clusterpoints = true` |


#### Additional Information

If a dataset has mixed geometries (some records have points, other have tracks)
the points are also rendered.

### Testing with cURL

```bash
# Get a vector tile
curl -o tile.pbf http://localhost:5023/api/tiles/your_table/14/2621/6333.pbf

# Check health
curl http://localhost:5023/api/tiles/health
```
## How It Works

1. **Tile Coordinates**: The API receives tile coordinates (z, x, y) in the Web Mercator projection
2. **Bounds Calculation**: Converts tile coordinates to geographic bounds
3. **PostGIS Query**: Uses `ST_AsMVTGeom` to prepare geometries and `ST_AsMVT` to generate MVT
4. **Spatial Filtering**: Queries only features that intersect with the tile bounds
5. **Protobuf Response**: Returns binary protobuf data (MVT format)

## Key Features

- ✅ Returns Mapbox Vector Tiles (MVT/protobuf format)
- ✅ Uses PostGIS ST_AsMVT for efficient tile generation
- ✅ Includes JSONB data in tiles
- ✅ Spatial indexing for performance
- ✅ Coordinate validation
- ✅ CORS enabled for web clients
- ✅ Swagger documentation

## How to use the api in a web application

Visit the `https://geo.api.opendatahub.testingmachine.eu/examples` section.
There are various maps with data from Open Data Hub Content Api.

Simply include the `vector-tile-map.js` in a html file  
`<script src="vector-tile-map.js"></script>`
initialize with config    

```html
    <!-- Initialize with your config -->
    <script>
        const myMap = new VectorTileMap({
            containerId: 'map',
            type: 'odhactivitypoi',
            apiUrl: 'https://geo.api.opendatahub.testingmachine.eu',
            additional: '?source=suedtirolwein',
            center: [11.35, 46.5],
            zoom: 10
        });
    </script>
```

## Performance Tips

1. **Create spatial indexes** on your geometry columns
2. **Use appropriate SRID** (4326 for lat/lon, 3857 for Web Mercator)
3. **Consider table partitioning** for large datasets
4. **Add caching** (Redis, CDN) for frequently accessed tiles
5. **Set appropriate zoom level limits** based on your data density

## Troubleshooting

### Empty tiles returned
- Check that your data intersects with the requested tile bounds
- Verify the SRID of your geometries matches the query
- Ensure PostGIS extension is installed: `SELECT postgis_version();`

### Performance issues
- Add spatial index: `CREATE INDEX idx_geo ON your_table USING GIST(geo);`
- Analyze query performance: `EXPLAIN ANALYZE` your query
- Consider using materialized views for complex queries

## Server-Side Clustering

Vector tiles use **grid clustering**: one `GROUP BY` over the cells of a grid laid over the tile (no pairwise distance search), so a tile of tens of thousands of points renders in well under a second.

- A tile has `round(512 / (1.7 × clusterradius))` cells per edge (6 with the default radius of 50), aligned to the tile edges so that no cell spans two tiles. A tile counts only the points whose cell lies in it, so a point on a shared edge is counted once.
- A cluster sits at the mean position of its members; a cell with one point returns that point unchanged. A MultiPoint is reduced to its centroid. The per-cell count and position come from an aggregate that never reads the properties; cells of up to 10 points are aggregated once more, directly from the points, for `members` and `data`. Output is ordered by `id`, so equal requests list their features in the same order.
- Content-type tiles no longer merge markers closer than 12 px before the grid: points merge only inside a grid cell, or when their coordinates are identical above `clustermaxzoom`.
- Zoom levels above `clustermaxzoom` (default 16) are not clustered; only points with identical coordinates stay merged.
- Layer tiles are cached in memory for `GEO_TILE_CACHE_SECONDS` (default 60, `0` disables), keyed by the layer version and the settings that shape the tile; concurrent identical requests share one render, which is cancelled when the last caller leaves; `GEO_TILE_RENDER_CONCURRENCY` (default 8) caps the renders querying the database at once; tile connections use `jit=off` (see DOCUMENTATION.md for the PgBouncer caveat).

**Cluster feature properties:**

- `count` → number of aggregated points  
- `cluster` → `true` / `false`
- `members` → JSON array of `{id, data}` when the cluster holds 2 to 10 points


## License

MIT
## Generic layer ingest

geo-api also loads arbitrary GeoJSONSeq, streamed as the body of `POST /api/layers/{key}?version={version}` (`Content-Type: application/geo+json-seq`), and serves them through `GET /api/tiles/layer/{key}/{z}/{x}/{y}.pbf`, or several keys merged into one tile through `GET /api/tiles/layers/{z}/{x}/{y}.pbf?keys={key},{key}`. An ingest may declare filterable properties (`filters=name:bool|enum[:layer],…`); their value counts are served at `GET /api/tiles/layer/{key}/filters` and the tiles accept `filter=name:value|value;name:value`, applied before clustering. Configure `GEO_INGEST_TOKEN` for authenticated ingest/delete requests and `PG_CONNECTION` (or `ConnectionStrings__PostgreSQL`) for geo-api's own PostGIS database. Ingest bodies are spooled to `GEO_INGEST_SPOOL_DIR` (default `<temp>/geo-api-ingest`) and limited by `GEO_INGEST_MAX_BODY_BYTES` (default 2 GiB). The embedded, idempotent layer migration runs at startup; the database must be reachable. Run one ingest service instance per geo database.

Build the service from the repository root:

```bash
docker build -t odh-geo-api:layers .
```

The image listens on port 8090 by default. See [Generic layers](DOCUMENTATION.md#generic-layers) for the ingest format, layer filters, atomic version swaps, status responses, multi-layer tile parameters and merged tiles.

### Tests in Docker

Unit tests need no network or database:

```bash
docker run --rm -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:9.0 \
  dotnet test --filter 'Category!=Integration'
```

To run the whole suite against a temporary PostGIS container with a random host port:

```bash
geo_test_container=$(docker run -d --rm -e POSTGRES_PASSWORD=geo-test -p 127.0.0.1::5432 postgis/postgis:16-3.5-alpine)
trap 'docker stop "$geo_test_container" >/dev/null' EXIT
until docker exec "$geo_test_container" pg_isready -U postgres >/dev/null 2>&1; do sleep 1; done
geo_test_port=$(docker port "$geo_test_container" 5432/tcp | cut -d: -f2)
docker run --rm --network host \
  -e GEO_TEST_CONNECTION="Host=127.0.0.1;Port=$geo_test_port;Database=postgres;Username=postgres;Password=geo-test" \
  -v "$PWD":/src -w /src mcr.microsoft.com/dotnet/sdk:9.0 dotnet test
```

The integration fixture creates and drops its own database, seeds deterministic legacy OpenDataHub features and posts GeoJSONSeq bodies, including generated multi-MB streams, to the in-process test server. Tests never call real endpoints. `--network host` above assumes Linux.
