-- typebeat-web migration 101: a search compares without accents, so "beyonce" finds Beyoncé and "don't" a title with a curly apostrophe.
--
-- Latin letters lose their accents and curly apostrophes are straight; every other script stays as it is. The game's song select has the
-- same rule (SearchTextFolding), and Search/SearchFold.cs does to the words that were typed what this does to the maps: the three go
-- together, and SearchFoldTest compares the two here letter by letter. A text without any of these characters is handed back unread.
CREATE FUNCTION search_fold(value text) RETURNS text
    LANGUAGE sql IMMUTABLE PARALLEL SAFE AS
$$
    SELECT CASE
        WHEN octet_length(value) = char_length(value) OR value !~ '[\u00c0-\u024f\u0300-\u036f\u1e00-\u1eff\u2018\u2019]' THEN value
        ELSE translate(translate(regexp_replace(value, '([A-Za-z\u00c0-\u024f\u1e00-\u1eff])[\u0300-\u036f]+', '\1', 'g'), U&'\2018\2019', ''''''),
            'ÀÁÂÃÄÅÇÈÉÊËÌÍÎÏÑÒÓÔÕÖÙÚÛÜÝàáâãäåçèéêëìíîïñòóôõöùúûüýÿĀāĂăĄąĆćĈĉĊċČčĎďĒēĔĕĖėĘęĚěĜĝĞğĠġĢģĤĥĨĩĪīĬĭĮįİĴĵĶķĹĺĻļĽľŃńŅņŇňŌōŎŏŐőŔŕŖŗŘřŚśŜŝŞşŠšŢţŤťŨũŪūŬŭŮůŰűŲųŴŵŶŷŸŹźŻżŽžƠơƯưǍǎǏǐǑǒǓǔǕǖǗǘǙǚǛǜǞǟǠǡǢǣǦǧǨǩǪǫǬǭǮǯǰǴǵǸǹǺǻǼǽǾǿȀȁȂȃȄȅȆȇȈȉȊȋȌȍȎȏȐȑȒȓȔȕȖȗȘșȚțȞȟȦȧȨȩȪȫȬȭȮȯȰȱȲȳḀḁḂḃḄḅḆḇḈḉḊḋḌḍḎḏḐḑḒḓḔḕḖḗḘḙḚḛḜḝḞḟḠḡḢḣḤḥḦḧḨḩḪḫḬḭḮḯḰḱḲḳḴḵḶḷḸḹḺḻḼḽḾḿṀṁṂṃṄṅṆṇṈṉṊṋṌṍṎṏṐṑṒṓṔṕṖṗṘṙṚṛṜṝṞṟṠṡṢṣṤṥṦṧṨṩṪṫṬṭṮṯṰṱṲṳṴṵṶṷṸṹṺṻṼṽṾṿẀẁẂẃẄẅẆẇẈẉẊẋẌẍẎẏẐẑẒẓẔẕẖẗẘẙẛẠạẢảẤấẦầẨẩẪẫẬậẮắẰằẲẳẴẵẶặẸẹẺẻẼẽẾếỀềỂểỄễỆệỈỉỊịỌọỎỏỐốỒồỔổỖỗỘộỚớỜờỞởỠỡỢợỤụỦủỨứỪừỬửỮữỰựỲỳỴỵỶỷỸỹ',
            'AAAAAACEEEEIIIINOOOOOUUUUYaaaaaaceeeeiiiinooooouuuuyyAaAaAaCcCcCcCcDdEeEeEeEeEeGgGgGgGgHhIiIiIiIiIJjKkLlLlLlNnNnNnOoOoOoRrRrRrSsSsSsSsTtTtUuUuUuUuUuUuWwYyYZzZzZzOoUuAaIiOoUuUuUuUuUuAaAaÆæGgKkOoOoƷʒjGgNnAaÆæØøAaAaEeEeIiIiOoOoRrRrUuUuSsTtHhAaEeOoOoOoOoYyAaBbBbBbCcDdDdDdDdDdEeEeEeEeEeFfGgHhHhHhHhHhIiIiKkKkKkLlLlLlLlMmMmMmNnNnNnNnOoOoOoOoPpPpRrRrRrRrSsSsSsSsSsTtTtTtTtUuUuUuUuUuVvVvWwWwWwWwWwXxXxYyZzZzZzhtwyſAaAaAaAaAaAaAaAaAaAaAaAaEeEeEeEeEeEeEeEeIiIiOoOoOoOoOoOoOoOoOoOoOoOoUuUuUuUuUuUuUuYyYyYyYy')
    END
$$;

-- What a word may be a part of. Stored, because folding every map again for each search takes ten times as long as the search itself.
-- The name in the other script stands on a line of its own, so that nothing matches across the two. The mapper's name has no accents.
ALTER TABLE beatmapsets
    ADD COLUMN title_folded  text GENERATED ALWAYS AS (search_fold(title || E'\n' || title_unicode)) STORED,
    ADD COLUMN artist_folded text GENERATED ALWAYS AS (search_fold(artist || E'\n' || artist_unicode)) STORED,
    ADD COLUMN tags_folded   text GENERATED ALWAYS AS (search_fold(tags)) STORED,
    ADD COLUMN source_folded text GENERATED ALWAYS AS (search_fold(source)) STORED;

-- The whole words, from the same texts. The expression is PackageIngest.SearchVectorSql, which has to stay the same as this one.
CREATE OR REPLACE FUNCTION refresh_search_of(mapper bigint) RETURNS void
    LANGUAGE sql AS
$$
    UPDATE beatmapsets s
    SET search =
        setweight(to_tsvector('simple', search_fold(s.title)), 'A')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.title_unicode, ''))), 'A')
        || setweight(to_tsvector('simple', search_fold(s.artist)), 'B')
        || setweight(to_tsvector('simple', search_fold(coalesce(s.artist_unicode, ''))), 'B')
        || setweight(to_tsvector('simple', coalesce(u.username::text, '')), 'C')
        || setweight(to_tsvector('simple', search_fold(s.tags)), 'D')
        || setweight(to_tsvector('simple', search_fold(s.source)), 'D')
    FROM users u
    WHERE u.id = mapper AND s.owner_id = u.id;
$$;

SELECT refresh_search_of(id) FROM users WHERE EXISTS (SELECT 1 FROM beatmapsets WHERE owner_id = users.id);
