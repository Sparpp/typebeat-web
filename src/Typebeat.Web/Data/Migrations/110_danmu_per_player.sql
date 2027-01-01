-- typebeat-web migration 110: a player may have several danmu on one difficulty (Social/Danmu.cs, MAX_PER_PLAYER), where
-- 108 allowed one. The index stays for reading a player's own on a difficulty, without being unique.

DROP INDEX IF EXISTS ux_danmu_user_beatmap;

CREATE INDEX IF NOT EXISTS ix_danmu_user_beatmap ON danmu (user_id, beatmap_id, id);
