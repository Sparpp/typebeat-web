-- typebeat-web migration 105: the plays on a map stop counting when it is taken down, as they did before 104.
--
-- They count again if the map is back and ranked. Nothing reads the two columns of 104 any more. They stay so that the version before this
-- one can still run on this database: without a value in taken_down_from, scoring_status is the map's own status.
DROP TRIGGER beatmapsets_takedown ON beatmapsets;

DROP FUNCTION remember_takedown();

UPDATE beatmapsets SET taken_down_from = NULL WHERE taken_down_from IS NOT NULL;
