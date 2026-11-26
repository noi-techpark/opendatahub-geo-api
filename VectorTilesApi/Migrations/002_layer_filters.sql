-- pending_filters is the declaration sent with the loading request; filters and filter_values describe the active
-- version and change only when it is published. Layers loaded before them have none.
ALTER TABLE layer ADD COLUMN IF NOT EXISTS pending_filters jsonb NOT NULL DEFAULT '[]';
ALTER TABLE layer ADD COLUMN IF NOT EXISTS filters jsonb NOT NULL DEFAULT '[]';
ALTER TABLE layer ADD COLUMN IF NOT EXISTS filter_values jsonb NOT NULL DEFAULT '[]';
