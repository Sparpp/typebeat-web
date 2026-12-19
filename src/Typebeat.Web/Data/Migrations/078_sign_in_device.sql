-- Sign-in history (060_sign_ins.sql) also keeps the id of the computer the game runs on
-- (x-client-device, Auth/SignInHistory.cs): a one-way code that stays the same when the game is
-- reinstalled. '' when none was sent: a browser, or a game from before it was added.
ALTER TABLE sign_ins ADD COLUMN device text NOT NULL DEFAULT '';

ALTER TABLE sign_ins
    DROP CONSTRAINT sign_ins_pkey,
    ADD CONSTRAINT sign_ins_pkey PRIMARY KEY (user_id, ip, instance, device);

CREATE INDEX ix_sign_ins_device ON sign_ins (device) WHERE device <> '';
