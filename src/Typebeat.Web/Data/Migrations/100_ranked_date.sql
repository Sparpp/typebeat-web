-- typebeat-web migration 100: when a map was first ranked, first loved and first released.
--
-- updated_at was sent as the ranked date, and it moves with every edit: an old map jumped to the top of "Date Ranked" when its mapper
-- changed the background. Released is the first day a map was ranked, loved or published as unranked, which "Newest maps" goes by.
ALTER TABLE beatmapsets
    ADD COLUMN first_ranked_at timestamptz,
    ADD COLUMN first_loved_at  timestamptz,
    ADD COLUMN released_at     timestamptz;

-- The review history has the real times. It does not go back to the first maps, and a map can only have been ranked after it was
-- submitted and before the history begins, so the day of submission stands in where there is no row: for a map that has the status today
-- and for one whose history begins with losing it. (updated_at would say nothing: every edit moved it.)
WITH moves AS (
    SELECT set_id, created_at, id,
           CASE WHEN action = 'rank' THEN 'ranked' WHEN action = 'love' THEN 'loved' END AS gained,
           CASE WHEN action = 'unrank' OR (action = 'auto_unrank' AND note LIKE 'ranked ->%') THEN 'ranked'
                WHEN action = 'unlove' OR (action = 'auto_unrank' AND note LIKE 'loved ->%') THEN 'loved' END AS lost
    FROM moderation_actions
    WHERE action IN ('rank', 'unrank', 'love', 'unlove', 'auto_unrank')
), firsts AS (
    SELECT DISTINCT ON (set_id, coalesce(gained, lost)) set_id, coalesce(gained, lost) AS status, gained IS NOT NULL AS known, created_at
    FROM moves
    WHERE coalesce(gained, lost) IS NOT NULL
    ORDER BY set_id, coalesce(gained, lost), created_at, id
), dates AS (
    SELECT s.id,
           CASE WHEN r.known THEN r.created_at WHEN r.set_id IS NOT NULL OR s.status = 'ranked' THEN s.submitted_at END AS ranked,
           CASE WHEN l.known THEN l.created_at WHEN l.set_id IS NOT NULL OR s.status = 'loved' THEN s.submitted_at END AS loved,
           -- Nothing records when a map became unranked. It is that from its submission on, unless its mapper changed their mind later.
           CASE WHEN s.status = 'unranked' OR EXISTS (SELECT 1 FROM moderation_actions m
                                                      WHERE m.set_id = s.id AND m.action = 'love' AND m.note LIKE 'unranked ->%')
                THEN s.submitted_at END AS unranked
    FROM beatmapsets s
    LEFT JOIN firsts r ON r.set_id = s.id AND r.status = 'ranked'
    LEFT JOIN firsts l ON l.set_id = s.id AND l.status = 'loved'
)
UPDATE beatmapsets s
SET first_ranked_at = d.ranked, first_loved_at = d.loved, released_at = least(d.ranked, d.loved, d.unranked)
FROM dates d
WHERE d.id = s.id AND (d.ranked IS NOT NULL OR d.loved IS NOT NULL OR d.unranked IS NOT NULL);

-- The ranked date the game shows and sorts by, which a map has for as long as it is ranked or loved.
ALTER TABLE beatmapsets
    ADD COLUMN ranked_date timestamptz GENERATED ALWAYS AS
        (CASE status WHEN 'ranked' THEN first_ranked_at WHEN 'loved' THEN first_loved_at END) STORED;

-- A trigger, so that every way a status moves is covered, by hand as well. The first time stands.
CREATE FUNCTION stamp_release() RETURNS trigger
    LANGUAGE plpgsql AS
$$
DECLARE
    at timestamptz := CASE TG_OP WHEN 'INSERT' THEN NEW.submitted_at ELSE now() END;
BEGIN
    IF NEW.status = 'ranked' THEN
        NEW.first_ranked_at := coalesce(NEW.first_ranked_at, at);
    ELSIF NEW.status = 'loved' THEN
        NEW.first_loved_at := coalesce(NEW.first_loved_at, at);
    END IF;

    IF NEW.status IN ('ranked', 'loved', 'unranked') THEN
        NEW.released_at := coalesce(NEW.released_at, at);
    END IF;

    RETURN NEW;
END
$$;

CREATE TRIGGER beatmapsets_release BEFORE INSERT OR UPDATE OF status ON beatmapsets
    FOR EACH ROW EXECUTE FUNCTION stamp_release();
