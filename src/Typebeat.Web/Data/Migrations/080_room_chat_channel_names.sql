-- typebeat-web migration 080: room chat channels are named "#mp_{room id}" (RoomChat.NameOf), no longer
-- osu-web's "#lazermp_{room id}" (065). The game names a room's channel the same way, so the stored rows
-- that a review reads back follow suit.
UPDATE chat_channels
SET name = '#mp_' || room_id
WHERE name = '#lazermp_' || room_id;
