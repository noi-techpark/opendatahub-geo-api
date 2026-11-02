CREATE EXTENSION IF NOT EXISTS postgis;
DO $$
DECLARE t text;
BEGIN
    FOREACH t IN ARRAY ARRAY['accommodations','events','smgpois','measuringpoints','webcams','venues',
        'metaregions','regions','tvs','municipalities','districts','skiareas','skiregions',
        'announcements','urbangreens','spatialdatas','geoshapes'] LOOP
        EXECUTE format('CREATE TABLE %I (
            id text PRIMARY KEY, data jsonb, gen_shortname text, name text,
            gen_position geometry(Geometry,4326), gen_center_position geometry(Geometry,4326),
            geo geometry(Geometry,4326), geometry4326 geometry(Geometry,4326),
            gen_access_role text[], gen_source text, source text, gen_tags text[], type text,
            gen_active boolean, gen_publishedon text[], gen_eventdates tsmultirange)', t);
        EXECUTE format('INSERT INTO %I VALUES (
            ''fixture'', ''{"Detail":{"de":{"Title":"Fixture"}},"Mapping":{"tirol.mapservices.eu":{"description":"Fixture"}}}'',
            ''Fixture'', ''Fixture'', ST_SetSRID(ST_Point(11.35,46.5),4326), ST_SetSRID(ST_Point(11.35,46.5),4326),
            ST_GeomFromText(''LINESTRING(11.34 46.5,11.36 46.5)'',4326),
            ST_GeomFromText(''LINESTRING(11.34 46.5,11.36 46.5)'',4326),
            ARRAY[''ANONYMOUS''], ''lts'', ''istat'', ARRAY[''music'',''cyclewaystyrol'',''hikingtrails''], ''municipality'',
            true, ARRAY[''idm-marketplace''], ''{[2020-01-01,2040-01-01)}''::tsmultirange)', t);
    END LOOP;
END $$;

INSERT INTO smgpois (id, data, gen_shortname, gen_position, gen_access_role, gen_active)
SELECT id, '{"name":"Charging station"}', 'Charging station', ST_SetSRID(ST_Point(11.771856,46.53295),4326), ARRAY['ANONYMOUS'], true
FROM unnest(ARRAY['echarging_neogy:9534742f9c5c49548193d8a4','echarging_neogy:2b6da89c52f742f38074c832',
    'echarging_neogy-ampeco:253822','echarging_neogy-ampeco:254670',
    'echarging_neogy-ampeco:253187','echarging_neogy-ampeco:253561']) AS id;
INSERT INTO smgpois (id, data, gen_shortname, gen_position, gen_access_role, gen_active) VALUES
    ('smgpoi75232fdd0cdb6584310eeabe88c11c4b_reduced', '{"name":"Nearby"}', 'Nearby', ST_SetSRID(ST_Point(11.2255,46.64458),4326), ARRAY['ANONYMOUS'], true),
    ('smgpoib37a49c5b8d284e2cfa4e024a34f58da_reduced', '{"name":"Nearby"}', 'Nearby', ST_SetSRID(ST_Point(11.22546,46.64458),4326), ARRAY['ANONYMOUS'], true);
