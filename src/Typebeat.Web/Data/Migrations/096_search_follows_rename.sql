-- typebeat-web migration 096: a map is found by the name its mapper has today.
--
-- beatmapsets.search holds the mapper's name beside the title and the artist, and was only written together with the map. So the maps of
-- a renamed account, or of an erased one, were still found by the old name, and a search for the new name with a word of a title found none.
--
-- The expression is PackageIngest.SearchVectorSql, which has to stay the same as this one.
CREATE FUNCTION refresh_search_of(mapper bigint) RETURNS void
    LANGUAGE sql AS
$$
    UPDATE beatmapsets s
    SET search =
        setweight(to_tsvector('simple', coalesce(s.title, '')), 'A')
        || setweight(to_tsvector('simple', coalesce(s.title_unicode, '')), 'A')
        || setweight(to_tsvector('simple', coalesce(s.artist, '')), 'B')
        || setweight(to_tsvector('simple', coalesce(s.artist_unicode, '')), 'B')
        || setweight(to_tsvector('simple', coalesce(u.username::text, '')), 'C')
        || setweight(to_tsvector('simple', coalesce(s.tags, '')), 'D')
        || setweight(to_tsvector('simple', coalesce(s.source, '')), 'D')
    FROM users u
    WHERE u.id = mapper AND s.owner_id = u.id;
$$;

-- SECURITY DEFINER as in 090: a login that may rename an account need not be able to change its maps.
CREATE FUNCTION refresh_search_after_rename() RETURNS trigger
    LANGUAGE plpgsql SECURITY DEFINER SET search_path = public, pg_temp AS
$$
BEGIN
    PERFORM refresh_search_of(NEW.id);
    RETURN NULL;
END
$$;

CREATE TRIGGER users_username_search AFTER UPDATE OF username ON users FOR EACH ROW
    WHEN (OLD.username::text <> NEW.username::text)
    EXECUTE FUNCTION refresh_search_after_rename();

-- The accounts renamed or erased before now.
SELECT refresh_search_of(id) FROM users WHERE EXISTS (SELECT 1 FROM beatmapsets WHERE owner_id = users.id);
