-- ============================================================================
-- Mirissa JetLiner: one sailing a day, 06:00 from Mirissa Harbour.
--
-- The operator runs a single morning departure. The tenant was seeded with
-- two (06:30 "Dawn Departure" and 10:00 "Morning Cruise"), so the website
-- booking form offered both, plus - before the slot fix on this branch - four
-- one-hour times on each boat.
--
--   * the dawn boat becomes the one departure, 06:00-10:00 every day
--   * the 10:00 boat is Archived, not deleted: bookings already made against
--     it keep their resource. The public catalog lists only Status =
--     'Available' resources, so it drops out of the form.
--
-- Run once in the Supabase SQL editor or via psql. One transaction; safe to
-- re-run. Pinned by resource id (see seed-mirissa-jetliner-packages.sql for
-- why this tenant is never pinned by email).
--
--   psql "$DATABASE_URL" -f scripts/fix-mirissa-jetliner-single-departure.sql
--
-- Schedule times are Sri Lanka wall-clock. The widget sends tz=330 with the
-- slot request, so 06:00 here is offered as 06:00 in Mirissa.
-- ============================================================================

BEGIN;

-- ── The one departure ───────────────────────────────────────────────────────
UPDATE "resources"
SET "Name"        = 'Whale Watching Boat - Morning Departure',
    "Code"        = 'MJL-DEP-0600',
    "Description" = 'Boarding 06:00 – 06:30 at Mirissa Harbour · departs 06:30',
    "CustomAttributes" = jsonb_set("CustomAttributes"::jsonb, '{departureTime}', '"06:00"')::text,
    "Status"      = 'Available',
    "UpdatedAt"   = now()
WHERE "Id" = '53595515-1c41-4619-aa33-fd02f0c0d20f'
  AND "TenantId" = 'f15bae97-fa7e-42f5-95b7-b624db319ad2';

-- The description is what the booking form shows under the boat's name,
-- so it carries the boarding window guests have to make.
-- 06:00-10:00 is exactly one 4-hour Whale Watching slot (and one Scuba /
-- Snorkeling slot), so the Time list shows a single choice.
UPDATE "resource_schedules"
SET "StartTime"   = '06:00:00',
    "EndTime"     = '10:00:00',
    "IsAvailable" = true,
    "UpdatedAt"   = now()
WHERE "ResourceId" = '53595515-1c41-4619-aa33-fd02f0c0d20f';

-- Any weekday that never had a row gets one, so no day falls back to 9-5.
INSERT INTO "resource_schedules"
  ("Id","ResourceId","DayOfWeek","StartTime","EndTime","IsAvailable","CreatedAt","UpdatedAt")
SELECT gen_random_uuid(), '53595515-1c41-4619-aa33-fd02f0c0d20f', d, '06:00:00', '10:00:00', true, now(), now()
FROM generate_series(0, 6) AS d
WHERE NOT EXISTS (
  SELECT 1 FROM "resource_schedules" s
  WHERE s."ResourceId" = '53595515-1c41-4619-aa33-fd02f0c0d20f' AND s."DayOfWeek" = d);

-- ── Retire the second sailing ───────────────────────────────────────────────
UPDATE "resources"
SET "Status" = 'Archived', "UpdatedAt" = now()
WHERE "Id" = 'c0cf0b48-b530-4238-a771-9805ffecb598'
  AND "TenantId" = 'f15bae97-fa7e-42f5-95b7-b624db319ad2';

-- ── Check ───────────────────────────────────────────────────────────────────
-- Expect: Morning Departure / Available / 7 rows of 06:00-10:00, and the
-- Morning Cruise Archived. Upcoming bookings still on the archived boat are
-- listed so they can be moved to the 06:00 sailing.
SELECT r."Name", r."Status", s."DayOfWeek", s."StartTime", s."EndTime"
FROM "resources" r
LEFT JOIN "resource_schedules" s ON s."ResourceId" = r."Id"
WHERE r."Id" IN ('53595515-1c41-4619-aa33-fd02f0c0d20f','c0cf0b48-b530-4238-a771-9805ffecb598')
ORDER BY r."Name", s."DayOfWeek";

SELECT b."Id", b."Title", b."StartTime" AT TIME ZONE 'UTC' AT TIME ZONE 'Asia/Colombo' AS starts_colombo, b."Status"
FROM "bookings" b
WHERE b."ResourceId" = 'c0cf0b48-b530-4238-a771-9805ffecb598'
  AND b."StartTime" > now()
  AND b."DeletedAt" IS NULL;

COMMIT;
