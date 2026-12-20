-- typebeat-web migration 079: how much of a difficulty is freestyle, for the freestyle: search filter.
--
-- The share, in percent, of the characters a player types (letters, digits and freestyle slots, not
-- spaces) that are freestyle slots. The game stores the same figure on its own maps
-- (TypeBeatBeatmap.FreestylePercentageOf) and the two must find the same maps;
-- tests/Typebeat.WireCompat/FreestylePercentageParityTest.cs holds them together.
--
-- NOT freestyle_cell_count / char_count (031), though both are stored: char_count counts the spaces
-- between words, and LyricPace skips a line that is one freestyle word, so neither sees all of a
-- map that is nothing else.
--
-- GENERATED from lyrics (018), which holds every line as it is stored in the .osu and therefore
-- keeps its '&' slots. So every row has it the moment this runs, ingest and the pace sweep need no
-- change, and it cannot fall behind the lyrics. The rest of what lyrics can hold is punctuation,
-- which is not typed. NULL where there is nothing typed to measure, which includes a row whose
-- lyrics were never filled in: such a difficulty matches no freestyle: filter.
ALTER TABLE beatmaps
    ADD COLUMN freestyle_percentage double precision
        GENERATED ALWAYS AS (
            100::double precision * (length(lyrics) - length(replace(lyrics, '&', '')))
            / NULLIF(length(regexp_replace(lyrics, '[^A-Za-z0-9&]', '', 'g')), 0)
        ) STORED;
