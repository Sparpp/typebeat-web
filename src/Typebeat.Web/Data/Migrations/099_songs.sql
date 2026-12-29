-- Songs: which mapsets map the same one. A player's pp and profile WPM count their best play per song across all of its
-- mapsets (Scoring/PpRanking.cs), so the full song, a cut, a sped-up version and a cover share one entry. The mapper
-- picks the song when submitting, and a reviewer can change it on the map's page (Songs/SongStore.cs).
CREATE TABLE songs
(
    id            bigint      GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    -- For a song picked from the outside list (Songs/SongCatalogue.cs): what stands for it there, and its names there.
    -- NULL for any other song, which goes by the names of its oldest mapset.
    catalogue_key text        UNIQUE,
    title         text,
    artist        text,
    created_at    timestamptz NOT NULL DEFAULT now(),
    CHECK ((catalogue_key IS NULL) = (title IS NULL) AND (title IS NULL) = (artist IS NULL))
);

-- NULL until the mapset's first upload gives it one (Songs/SongBackfill.cs for the mapsets that were here before). A
-- mapset without a song counts as a song of its own.
ALTER TABLE beatmapsets ADD COLUMN song_id bigint REFERENCES songs (id);

CREATE INDEX ix_beatmapsets_song ON beatmapsets (song_id);

-- The phrases in a mapset's words, each as a number (Songs/SongText.cs), which is how the maps of one song find each
-- other whatever they are called. version is how they were read: an older one is read again.
CREATE TABLE beatmapset_phrases
(
    set_id  bigint   PRIMARY KEY REFERENCES beatmapsets (id) ON DELETE CASCADE,
    version smallint NOT NULL,
    phrases bigint[] NOT NULL
);
