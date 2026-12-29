-- typebeat-web migration 104: the plays on a ranked map keep counting after it is taken down.
--
-- A map taken off the site ('removed' or 'deleted') is served to nobody, but the plays made while it was ranked are still their players'.
-- The status it went from is written down by a trigger, so that a takedown by hand is covered, and forgotten when the map is back.
-- Setting it to NULL by hand is how the plays on a map that should never have counted stop counting.
ALTER TABLE beatmapsets
    ADD COLUMN taken_down_from text;

ALTER TABLE beatmapsets
    ADD CONSTRAINT beatmapsets_taken_down_from_check
    CHECK (taken_down_from IS NULL OR status IN ('removed', 'deleted'));

CREATE FUNCTION remember_takedown() RETURNS trigger
    LANGUAGE plpgsql AS
$$
BEGIN
    IF NEW.status NOT IN ('removed', 'deleted') THEN
        NEW.taken_down_from := NULL;
    ELSIF OLD.status NOT IN ('removed', 'deleted') THEN
        NEW.taken_down_from := OLD.status;
    END IF;

    RETURN NEW;
END
$$;

CREATE TRIGGER beatmapsets_takedown BEFORE UPDATE OF status ON beatmapsets
    FOR EACH ROW EXECUTE FUNCTION remember_takedown();

-- The status a map's plays count under, which every total and every player's list of plays reads: the map's own, unless it was taken down
-- while its plays ranked. Whether the map itself may be seen is never decided by this one.
ALTER TABLE beatmapsets
    ADD COLUMN scoring_status text NOT NULL GENERATED ALWAYS AS
        (CASE WHEN taken_down_from IN ('ranked', 'loved') THEN taken_down_from ELSE status END) STORED;

-- Without figures on the new column the rankings are planned as if hardly any map were ranked.
ANALYZE beatmapsets;
