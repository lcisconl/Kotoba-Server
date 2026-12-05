-- Works: long texts (novels, game scripts) imported as ordered parts. Each part is an ordinary text
-- source (so reading, word capture and difficulty work unchanged) with work_id / work_index / chapter.

create table works (
    id              bigint generated always as identity primary key,
    user_id         bigint not null references users (id) on delete cascade,
    title           text not null,
    char_count      int not null default 0,
    last_source_id  bigint,                      -- the part opened last (reading position)
    created_at      timestamptz not null default now(),
    updated_at      timestamptz not null default now()
);
create index works_user_created on works (user_id, created_at desc, id desc);

alter table sources
    add column work_id    bigint references works (id) on delete cascade,
    add column work_index int,                   -- 0-based order within the work
    add column chapter    text;                  -- chapter heading the part belongs to
create index sources_work on sources (work_id, work_index) where work_id is not null;

alter table works enable row level security;
alter table works force row level security;
create policy works_owner on works
    using (user_id = nullif(current_setting('app.user_id', true), '')::bigint)
    with check (user_id = nullif(current_setting('app.user_id', true), '')::bigint);
