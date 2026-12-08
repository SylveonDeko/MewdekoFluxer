-- Lets a community turn off the notice posted to the go-live channel when its linked Twitch stream ends.
-- Migration: 351-AddTwitchNotifyOffline.sql

ALTER TABLE "TwitchGuildConfigs"
    ADD COLUMN IF NOT EXISTS "NotifyOffline" BOOLEAN NOT NULL DEFAULT TRUE;
