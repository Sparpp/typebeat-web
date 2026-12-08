-- The review queue (sign_in_reviews, 060_sign_ins.sql) belongs to the private anti-cheat service
-- from here on, so it moves to that service's own schema. The site only records sign-ins
-- (Auth/SignInHistory.cs) and deletes queued reviews when an account is erased; it no longer
-- raises them. The service may have created its copy first, in which case the rows are merged.
CREATE SCHEMA IF NOT EXISTS anticheat;

DO $$
BEGIN
    IF to_regclass('anticheat.sign_in_reviews') IS NULL THEN
        ALTER TABLE public.sign_in_reviews SET SCHEMA anticheat;
    ELSE
        INSERT INTO anticheat.sign_in_reviews (user_id, other_user_id, via, created_at, reviewed_at)
        SELECT user_id, other_user_id, via, created_at, reviewed_at FROM public.sign_in_reviews
        ON CONFLICT (user_id, other_user_id, via) DO NOTHING;
        DROP TABLE public.sign_in_reviews;
    END IF;
END
$$;
