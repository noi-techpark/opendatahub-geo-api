-- A loading version names the instance that loads it and when that instance last renewed it, so that an instance
-- cleans only the loads of instances that stopped. Loads already running get one stale period to be renewed.
ALTER TABLE layer ADD COLUMN loader text, ADD COLUMN heartbeat_at timestamptz;
UPDATE layer SET heartbeat_at = clock_timestamp() WHERE status = 'loading';
