-- Kotoba schema v1. Applied by `Kotoba.Api migrate` as the owner role.
-- Per-user tables have ENABLE + FORCE ROW LEVEL SECURITY; the app role is not the owner and
-- has no BYPASSRLS, so every query is limited to app.user_id (set by the connection interceptor).

create table app_meta (
    key        text primary key,
    value      jsonb not null,
    updated_at timestamptz not null default now()
);

-- ---- accounts (no RLS) -------------------------------------------------------------------------

create table users (
    id            bigint generated always as identity primary key,
    username      text not null,
    username_norm text not null unique,
    password_hash text not null,
    role          text not null default 'user' check (role in ('admin', 'user')),
    disabled      boolean not null default false,
    ocr_per_day   int not null default 50,
    storage_mb    int not null default 1024,
    created_at    timestamptz not null default now()
);

create table invites (
    code       text primary key,
    created_by bigint references users (id) on delete set null,
    created_at timestamptz not null default now(),
    expires_at timestamptz not null,
    max_uses   int not null default 1,
    uses       int not null default 0
);

-- One row per signed-in device; the current refresh token is stored as a SHA-256 hash.
create table auth_sessions (
    id           bigint generated always as identity primary key,
    user_id      bigint not null references users (id) on delete cascade,
    device_name  text not null,
    token_hash   bytea not null unique,
    created_at   timestamptz not null default now(),
    last_seen_at timestamptz not null default now(),
    expires_at   timestamptz not null,
    revoked_at   timestamptz
);
create index auth_sessions_user on auth_sessions (user_id);

-- Every refresh token that was rotated away; presenting one again revokes its session (reuse detection).
create table retired_refresh_tokens (
    token_hash bytea primary key,
    session_id bigint not null references auth_sessions (id) on delete cascade,
    retired_at timestamptz not null default now()
);

create table usage_counters (
    user_id bigint not null references users (id) on delete cascade,
    day     date not null,
    ocr     int not null default 0,
    primary key (user_id, day)
);

-- ---- per-user data (RLS) -----------------------------------------------------------------------

create table user_settings (
    user_id            bigint primary key references users (id) on delete cascade,
    my_level           text,
    voice_id           int not null default 3,
    daily_new_limit    int not null default 20,
    furigana_default   boolean not null default true,
    default_card_types text[] not null default '{recognition,recall}',
    updated_at         timestamptz not null default now()
);

create table sources (
    id              bigint generated always as identity primary key,
    user_id         bigint not null references users (id) on delete cascade,
    type            text not null,
    title           text not null,
    text            text not null default '',
    char_count      int not null default 0,
    status          text not null default 'ready' check (status in ('pending', 'ready', 'failed')),
    error           text,
    ocr_mode        text,
    image_path      text,
    image_bytes     bigint not null default 0,
    ocr             jsonb,
    analysis        jsonb,
    difficulty      jsonb,
    difficulty_rank double precision,
    created_at      timestamptz not null default now(),
    updated_at      timestamptz not null default now()
);
create index sources_user_created on sources (user_id, created_at desc, id desc);

create table words (
    id               bigint generated always as identity primary key,
    user_id          bigint not null references users (id) on delete cascade,
    lemma            text not null,
    reading          text not null,
    pos              text not null,
    verb_class       text,
    suru             boolean not null default false,
    jmdict_id        int,
    status           text not null check (status in ('learning', 'known', 'ignored')),
    tags             text[] not null default '{}',
    custom_meaning   text,
    mnemonic         text,
    level            text,
    level_estimated  boolean not null default false,
    difficulty_score double precision,
    created_at       timestamptz not null default now(),
    updated_at       timestamptz not null default now(),
    deleted_at       timestamptz
);
create unique index words_user_lemma_reading on words (user_id, lemma, reading) where deleted_at is null;
create index words_user_updated on words (user_id, updated_at);
create index words_user_jmdict on words (user_id, jmdict_id);
create index words_tags on words using gin (tags);

create table examples (
    id                 bigint generated always as identity primary key,
    user_id            bigint not null references users (id) on delete cascade,
    word_id            bigint not null references words (id) on delete cascade,
    text               text not null,
    text_hash          bytea not null,
    surface            text not null,
    start_offset       int not null,
    end_offset         int not null,
    translation        text,
    translation_source text check (translation_source in ('custom')),
    source_id          bigint references sources (id) on delete set null,
    created_at         timestamptz not null default now(),
    updated_at         timestamptz not null default now(),
    deleted_at         timestamptz
);
create index examples_word on examples (word_id);
create index examples_user_updated on examples (user_id, updated_at);
create index examples_hash on examples (text_hash);
create index examples_source on examples (source_id);

create table cards (
    id              bigint generated always as identity primary key,
    user_id         bigint not null references users (id) on delete cascade,
    word_id         bigint not null references words (id) on delete cascade,
    type            text not null check (type in ('recognition', 'recall', 'listening')),
    model           text not null default 'FSRS-6',
    due_at          timestamptz not null,
    last_review_at  timestamptz,
    stability       double precision not null default 0,
    difficulty      double precision not null default 0,
    state           smallint not null default 0,
    schedule_status text not null default 'new',
    learning_step   int not null default 0,
    scheduled_days  int not null default 0,
    reps            int not null default 0,
    lapses          int not null default 0,
    suspended       boolean not null default false,
    created_at      timestamptz not null default now(),
    updated_at      timestamptz not null default now(),
    deleted_at      timestamptz
);
create unique index cards_word_type on cards (word_id, type) where deleted_at is null;
create index cards_user_updated on cards (user_id, updated_at);
create index cards_user_due on cards (user_id, state, due_at) where deleted_at is null;

create table review_logs (
    id          bigint generated always as identity primary key,
    user_id     bigint not null references users (id) on delete cascade,
    card_id     bigint not null references cards (id) on delete cascade,
    client_id   uuid not null,
    rating      smallint not null check (rating between 1 and 4),
    reviewed_at timestamptz not null,
    duration_ms int,
    device_id   text,
    was_new     boolean not null default false,
    card_state  smallint,
    created_at  timestamptz not null default now(),
    unique (user_id, client_id)
);
create index review_logs_card on review_logs (card_id, reviewed_at, id);
create index review_logs_user_time on review_logs (user_id, reviewed_at);

-- ---- dictionaries (global, read-mostly, no RLS) ------------------------------------------------

create table dict_entries (
    jmdict_id        int primary key,
    kanji            text[] not null default '{}',
    kana             text[] not null default '{}',
    common           boolean not null default false,
    -- [{pos: [jmdict tags], en: [english], zh: [Tomoshi simplified Chinese]}], in JMdict sense order
    senses           jsonb not null default '[]',
    level            text,
    level_estimated  boolean not null default false,
    difficulty_score double precision,
    freq_zipf        double precision,
    freq_rank        int
);
create index dict_entries_kanji on dict_entries using gin (kanji);
create index dict_entries_kana on dict_entries using gin (kana);

-- Flattened headwords (kanji and kana forms) for exact and prefix lookup.
create table dict_headwords (
    headword  text not null,
    jmdict_id int not null references dict_entries (jmdict_id) on delete cascade,
    is_kana   boolean not null,
    primary key (headword, jmdict_id)
);
create index dict_headwords_prefix on dict_headwords (headword text_pattern_ops);
create index dict_headwords_entry on dict_headwords (jmdict_id);

create table wikt_entries (
    id       bigint generated always as identity primary key,
    word     text not null,
    readings text[] not null default '{}',
    pos      text not null default '',
    glosses  text[] not null
);
create index wikt_entries_word on wikt_entries (word);

create table kanji (
    literal  text primary key,
    on_yomi  text[] not null default '{}',
    kun_yomi text[] not null default '{}',
    meanings text[] not null default '{}',
    grade    int,
    strokes  int,
    freq     int,
    jlpt_old int,
    radicals text[] not null default '{}'
);

create table jlpt_words (
    jmdict_id int not null,
    level     text not null,
    kanji     text,
    kana      text not null,
    primary key (jmdict_id, level)
);
create index jlpt_words_level on jlpt_words (level);

create table word_freq (
    word text primary key,
    zipf double precision not null
);

create table pitch_accents (
    word    text not null,
    reading text not null,
    accents int[] not null,
    primary key (word, reading)
);

create table tatoeba_pairs (
    ja_id int primary key,
    ja    text not null,
    zh    text not null
);

create table tatoeba_index (
    lemma   text not null,
    reading text not null,
    ja_id   int not null,
    primary key (lemma, reading, ja_id)
);

-- Global LLM caches (shared by all users).
create table ai_glosses (
    lemma      text not null,
    reading    text not null,
    zh         text[] not null default '{}',
    status     text not null default 'pending' check (status in ('pending', 'done', 'failed')),
    error      text,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now(),
    primary key (lemma, reading)
);

create table sentence_translations (
    text_hash  bytea primary key,
    text       text not null,
    zh         text,
    status     text not null default 'pending' check (status in ('pending', 'done', 'failed')),
    error      text,
    created_at timestamptz not null default now(),
    updated_at timestamptz not null default now()
);

-- ---- job queue (no RLS; handlers set the user context from user_id) ----------------------------

create table jobs (
    id           bigint generated always as identity primary key,
    queue        text not null,
    type         text not null,
    priority     int not null default 0,
    run_at       timestamptz not null default now(),
    status       text not null default 'queued' check (status in ('queued', 'running', 'done', 'failed', 'dead')),
    attempts     int not null default 0,
    max_attempts int not null default 5,
    locked_by    text,
    locked_until timestamptz,
    payload      jsonb not null default '{}',
    result       jsonb,
    last_error   text,
    user_id      bigint references users (id) on delete cascade,
    created_at   timestamptz not null default now(),
    updated_at   timestamptz not null default now()
);
create index jobs_dequeue on jobs (queue, priority desc, run_at, id) where status = 'queued';
create index jobs_running on jobs (locked_until) where status = 'running';
create index jobs_user on jobs (user_id, created_at desc);

create or replace function jobs_notify() returns trigger language plpgsql as $$
begin
    perform pg_notify('kotoba_jobs', new.queue);
    return new;
end $$;

create trigger jobs_notify_insert after insert on jobs
    for each row when (new.status = 'queued') execute function jobs_notify();
create trigger jobs_notify_requeue after update of status, run_at on jobs
    for each row when (new.status = 'queued') execute function jobs_notify();

-- Worker heartbeats (health: ocr = a worker seen recently).
create table worker_heartbeats (
    worker_id text primary key,
    queues    text[] not null,
    seen_at   timestamptz not null default now()
);

-- ---- row level security ------------------------------------------------------------------------

do $$
declare t text;
begin
    foreach t in array array['user_settings', 'sources', 'words', 'examples', 'cards', 'review_logs'] loop
        execute format('alter table %I enable row level security', t);
        execute format('alter table %I force row level security', t);
        execute format($p$create policy %I on %I
            using (user_id = nullif(current_setting('app.user_id', true), '')::bigint)
            with check (user_id = nullif(current_setting('app.user_id', true), '')::bigint)$p$, t || '_owner', t);
    end loop;
end $$;

-- Cross-user aggregates for the admin pages (SECURITY DEFINER runs as the owner, bypassing RLS).
create or replace function admin_word_counts() returns table (user_id bigint, word_count bigint)
    language sql stable security definer set search_path = public as $$
    select w.user_id, count(*) from words w where w.deleted_at is null group by w.user_id
$$;

create or replace function admin_totals() returns table (words bigint, sources bigint)
    language sql stable security definer set search_path = public as $$
    select (select count(*) from words where deleted_at is null), (select count(*) from sources)
$$;

create or replace function admin_storage_bytes(p_user bigint) returns bigint
    language sql stable security definer set search_path = public as $$
    select coalesce(sum(image_bytes), 0)::bigint from sources where user_id = p_user
$$;
