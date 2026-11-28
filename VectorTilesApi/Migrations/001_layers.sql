-- IF NOT EXISTS adopts databases whose layer tables predate the layer_migration ledger.
CREATE EXTENSION IF NOT EXISTS postgis;

CREATE TABLE IF NOT EXISTS layer (
    key text PRIMARY KEY,
    version text NOT NULL,
    request_id uuid NOT NULL,
    active_id uuid,
    status text NOT NULL CHECK (status IN ('loading', 'ready', 'failed')),
    feature_count bigint NOT NULL DEFAULT 0,
    bounds double precision[],
    layers text[] NOT NULL DEFAULT '{}',
    error text
);

-- The generation distinguishes repeated loads with the same caller-supplied version.
CREATE TABLE IF NOT EXISTS layer_feature (
    key text NOT NULL REFERENCES layer(key) ON DELETE CASCADE,
    generation uuid NOT NULL,
    version text NOT NULL,
    layer text NOT NULL,
    fid text NOT NULL,
    geom geometry(Geometry,4326) NOT NULL,
    props jsonb NOT NULL,
    PRIMARY KEY (key, generation, layer, fid)
);
CREATE INDEX IF NOT EXISTS layer_feature_geom_idx ON layer_feature USING gist(geom);
