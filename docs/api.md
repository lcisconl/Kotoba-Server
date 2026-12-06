# Kotoba API contract (v1)

Single source of truth for the server (C#) and the Expo app. All paths are under `/api`.
JSON uses camelCase. Timestamps are ISO-8601 UTC strings (`2026-12-04T09:30:00Z`).
Text offsets (`start`, `end`) are **UTF-16 code-unit indices** into the source text (the same
indexing JavaScript and C# strings use). `end` is exclusive.

Errors use `application/problem+json`:

```ts
type Problem = { type?: string; title: string; status: number; detail?: string; code?: string };
```

`code` values used by the client: `invalid_credentials`, `invite_invalid`, `username_taken`,
`token_expired`, `refresh_invalid`, `quota_exceeded`, `not_found`, `validation`, `ocr_failed`.

## Shared types

```ts
type PosCategory = 'noun' | 'verb' | 'i_adj' | 'na_adj' | 'adverb' | 'other';
type VerbClass = 'godan' | 'ichidan' | 'suru' | 'kuru' | null;
type JlptLevel = 'N5' | 'N4' | 'N3' | 'N2' | 'N1' | 'beyond';
type WordStatus = 'new' | 'learning' | 'known' | 'ignored';   // 'new' = not in my library
type CardType = 'recognition' | 'recall' | 'listening'   // word cards
              | 'grammar_usage' | 'grammar_cloze';          // grammar cards (see Grammar)
type Quad = [[number, number], [number, number], [number, number], [number, number]]; // image px, clockwise from top-left

type RubySegment = { t: string; r?: string };  // r = hiragana reading over t (only on kanji runs)

type AnalyzedToken = {
  text: string;             // display chunk, e.g. "食べられなかった"
  start: number; end: number;
  clickable: boolean;       // false for particles, auxiliaries, symbols, numbers
  lemma: string | null;     // "食べる"
  reading: string | null;   // hiragana reading of lemma, "たべる"
  pos: PosCategory | null;
  verbClass: VerbClass;
  suru: boolean;            // noun that takes する (勉強)
  proper: boolean;          // proper noun (人名/地名…)
  ruby: RubySegment[];      // furigana for `text`
  parts?: AnalyzedToken[];  // present when the chunk is a merged compound; long-press splits into these
  jmdictId: number | null;
  level: JlptLevel | null;
  levelEstimated: boolean;  // true = estimated from frequency/kanji, false = from the JLPT list
  status: WordStatus;
  wordId: number | null;    // my word id when status != 'new'
  boxes?: Quad[];           // only for image sources; one quad per OCR line the token touches
};

type Sentence = { text: string; start: number; end: number; tokens: AnalyzedToken[]; grammar: GrammarHit[] };

// A grammar point detected in a sentence (rule-based, see docs/grammar-design.md).
type GrammarHit = {
  grammarId: number;
  level: JlptLevel;                 // N5..N1
  pattern: string;                  // "Verb たことがある"
  spans: [number, number][];        // offsets into the source text, one per pattern segment (あまり…ない)
  display: 'highlight' | 'panel';    // panel = very common/ambiguous: sentence panel only, never underlined
  status: WordStatus;               // mine; 'new' = not in my grammar library
  userGrammarId: number | null;
};

type ArticleDifficulty = {
  coverage: number;          // 0..1, share of clickable non-proper tokens whose word is learning/known
  tokenCount: number;        // clickable non-proper tokens
  distribution: Record<JlptLevel, number>; // token counts per level (unknown level counted as 'beyond')
  suggestedLevel: JlptLevel | null;        // lowest level L where tokens at <= L reach 95%
  grammarCount: number;                    // grammar hits in the text
  grammarDistribution: Record<JlptLevel, number>;
  grammarSuggestedLevel: JlptLevel | null; // same 95% rule over grammar hits
  overallLevel: JlptLevel | null;          // the harder of suggestedLevel and grammarSuggestedLevel
};

type SourceType = 'text' | 'url' | 'image' | 'manual';
type SourceSummary = {
  id: number; type: SourceType; title: string; createdAt: string;
  charCount: number; difficulty: ArticleDifficulty | null; hasImage: boolean;
};

// [start, end) = the line's text in Analysis.text. Image sources join OCR lines into paragraphs:
// a column / row that wraps on to the next continues without a separator (a space between Latin
// words), so a word or sentence can span two lines; '\n' only between paragraphs and blocks
// (manga mode: between bubbles).
type OcrLine = { box: Quad; text: string; start: number; end: number; vertical: boolean };

type Analysis = {
  source: SourceSummary | null;   // null when save=false
  text: string;
  sentences: Sentence[];
  difficulty: ArticleDifficulty;
  image?: { width: number; height: number; lines: OcrLine[] };  // image sources only
  work?: WorkPosition;            // parts of imported works only (see Works)
};

type Meaning = {
  source: 'custom' | 'tomoshi' | 'wiktionary' | 'ai' | 'none';
  zh: string[];              // short Chinese glosses to show on cards/lists
  pending: boolean;          // AI gloss queued/generating
};

type Word = {
  id: number; lemma: string; reading: string;
  pos: PosCategory; verbClass: VerbClass; suru: boolean;
  jmdictId: number | null;
  status: Exclude<WordStatus, 'new'>;
  tags: string[];
  customMeaning: string | null;
  mnemonic: string | null;
  meaning: Meaning;
  level: JlptLevel | null; levelEstimated: boolean; difficultyScore: number | null; // 0..100
  pitch: number[] | null;    // accent positions (0 = heiban)
  createdAt: string; updatedAt: string; deletedAt: string | null;
};

type Example = {
  id: number; wordId: number;
  text: string; surface: string; start: number; end: number;  // offsets of surface within text
  translation: string | null;
  translationSource: 'custom' | 'ai' | null;
  translationPending: boolean;
  sourceId: number | null;
  updatedAt: string; deletedAt: string | null;
};

// FSRS-6 card in the exact shape of ts-fsrs 6.0.1 (id doubles as ts-fsrs cardId).
// state: 0 New, 1 Learning, 2 Review, 3 Relearning (ts-fsrs State).
type Card = {
  id: number; type: CardType;
  wordId: number | null;           // word cards
  userGrammarId: number | null;    // grammar cards (grammar_usage, grammar_cloze)
  dueAt: string; lastReviewAt: string | null;
  stability: number; difficulty: number;
  state: 0 | 1 | 2 | 3;
  scheduleStatus: 'new' | 'learning' | 'review' | 'relearning';
  learningStep: number; scheduledDays: number;
  reps: number; lapses: number;
  suspended: boolean; updatedAt: string; deletedAt: string | null;
};

type User = { id: number; username: string; role: 'admin' | 'user'; settings: UserSettings };
type UserSettings = {
  myLevel: JlptLevel | null;     // reading view only highlights unknown words at/above this level
  voiceId: number;               // VOICEVOX style id
  dailyNewLimit: number;         // default 20
  furiganaDefault: boolean;      // default true
  defaultCardTypes: CardType[];  // default ['recognition','recall'] (word card types only)
  dailyNewGrammarLimit: number;  // default 5, separate from dailyNewLimit
  grammarUnderline: boolean;     // reader: underline grammar by default (default false)
};

type Paged<T> = { items: T[]; nextCursor: string | null };
```

FSRS is shared by server and client and must be configured identically. The client pins
`ts-fsrs` to exactly `6.0.1` and always creates the scheduler with every option explicit
(a bare `DefaultScheduler()` selects FSRS-7):

```ts
await DefaultScheduler({ version: 'FSRS-6', enableFuzz: false, enableShortTerm: true,
  learningSteps: ['1m', '10m'], relearningSteps: ['10m'], desiredRetention: 0.9, maximumInterval: 36500 })
```

The server (`Kotoba.Srs`, a C# port of ts-fsrs 6.0.1 FSRS-6) is authoritative: it replays each
card's append-only review log ordered by `reviewedAt` (tie-break: server log id) from a new card
and overwrites the client's provisional state on sync. Day boundaries are UTC midnight, as in
ts-fsrs. Each card stores `model = 'FSRS-6'` so a later model change can replay history.

## Auth

Access token: JWT, 15 min, `Authorization: Bearer <token>`. Refresh token: opaque, 60 days,
rotated on every refresh, one per device.

```ts
type AuthResult = { accessToken: string; accessTokenExpiresAt: string; refreshToken: string; user: User };
```

| Method | Path | Body | Response |
|---|---|---|---|
| POST | `/auth/register` | `{ inviteCode, username, password, deviceName }` | `AuthResult` |
| POST | `/auth/login` | `{ username, password, deviceName }` | `AuthResult` |
| POST | `/auth/refresh` | `{ refreshToken }` | `AuthResult` |
| POST | `/auth/logout` | `{ refreshToken }` | 204 |
| GET | `/me` | | `User` |
| PATCH | `/me/settings` | `Partial<UserSettings>` | `UserSettings` |
| POST | `/me/password` | `{ oldPassword, newPassword }` | 204 |
| GET | `/me/sessions` | | `{ id, deviceName, createdAt, lastSeenAt, current }[]` |
| DELETE | `/me/sessions/{id}` | | 204 |

Username: 3–32 chars `[A-Za-z0-9_.-]`. Password: 8–128 chars.

## Analyze & sources

| Method | Path | Body / query | Response |
|---|---|---|---|
| POST | `/analyze/text` | `{ text, title?, save? = true }` (text ≤ 50 000 chars) | `Analysis` |
| POST | `/analyze/url` | `{ url }` — server fetches the page, extracts the article | `Analysis` |
| POST | `/analyze/image` | multipart: `file` (jpeg/png/webp ≤ 15 MB), `mode` = `general`\|`manga`, `title?` | `{ jobId, sourceId }` (202) |
| GET | `/jobs/{id}` | | `Job` |
| GET | `/sources` | `?sort=recent\|difficulty&type=&cursor=&limit=` | `Paged<SourceSummary>` |
| GET | `/sources/{id}` | | `Analysis` (re-computed with my current word statuses) |
| GET | `/sources/{id}/image` | | image bytes (auth required) |
| DELETE | `/sources/{id}` | | 204 |

```ts
type Job = {
  id: number; type: 'ocr' | 'ai_gloss' | 'translate';
  status: 'queued' | 'running' | 'done' | 'failed';
  error: string | null;
  result: Analysis | null;   // for ocr jobs when done
  createdAt: string; updatedAt: string;
};
```

The client polls `/jobs/{id}` every 1.5 s while `queued`/`running`.

## Works

Long texts (novels, game scripts; up to 2 000 000 characters) are imported as a **work**: the server
splits the text into chapters at heading lines (`# …`, 「第N章」/「第三話」, 序章, 終章, プロローグ,
エピローグ, 幕間, 番外, `Chapter N`) and every chapter into parts of about 4 000 characters (cut at blank
lines where possible, never over ~6 000). Each part is an ordinary text source (`GET /sources/{id}`),
analysed by a background job; opening a part that is not analysed yet analyses it on the spot.
Parts are left out of `GET /sources` unless `?work={id}` is given.

| Method | Path | Body / query | Response |
|---|---|---|---|
| GET | `/works` | `?cursor=&limit=` | `Paged<WorkSummary>` (newest first) |
| POST | `/works` | multipart: `file` (.txt ≤ 12 MB; UTF-8, UTF-16 with BOM or Shift_JIS), `title?` (default: file name) — or JSON `{ title?, text }` | `WorkDetail` (201) |
| GET | `/works/{id}` | | `WorkDetail` |
| DELETE | `/works/{id}` | | 204 (deletes its parts) |

```ts
type WorkSummary = {
  id: number; title: string; createdAt: string; charCount: number;
  partCount: number; readyCount: number;   // parts analysed so far
  chapterCount: number;
  lastSourceId: number | null; lastIndex: number | null;  // the part opened last
  difficulty: ArticleDifficulty | null;    // combined over the analysed parts
};
type WorkPart = {
  sourceId: number; index: number; chapter: string | null;
  title: string;                           // "第1章 (2/7)", or the chapter when it was not cut
  charCount: number; ready: boolean; difficulty: ArticleDifficulty | null;
};
type WorkDetail = { work: WorkSummary; parts: WorkPart[] };

// Analysis.work, present for parts of a work (opening a part also records it as lastSourceId):
type WorkPosition = {
  id: number; title: string; chapter: string | null;
  index: number; count: number; prevSourceId: number | null; nextSourceId: number | null;
};
```

## Dictionary

`GET /dict/lookup?lemma=&reading=` — exact lookup for a token. `GET /dict/search?q=&limit=` —
prefix search on kanji/kana headwords for manual add (returns `DictEntry[]`).

```ts
type DictSense = { pos: string[]; en: string[]; zh: string[] };
type DictEntry = {
  jmdictId: number; kanji: string[]; kana: string[]; common: boolean;
  senses: DictSense[];                       // zh from Tomoshi (simplified)
  wiktionaryZh: { pos: string; glosses: string[] }[];   // human-written supplement
  pitch: number[] | null;
  level: JlptLevel | null; levelEstimated: boolean; difficultyScore: number | null;
};
type KanjiInfo = {
  literal: string; on: string[]; kun: string[]; meanings: string[];
  grade: number | null; strokes: number | null; freq: number | null; jlptOld: number | null;
  radicals: string[];
};
type TatoebaExample = { ja: string; zh: string };
type LookupResult = {
  entries: DictEntry[];                 // best match first
  aiGloss: { zh: string[]; createdAt: string } | null;
  aiGlossPending: boolean;              // server queued an AI gloss because no dictionary has a Chinese meaning
  kanji: KanjiInfo[];                   // each kanji in the lemma, in order
  examples: TatoebaExample[];           // up to 5
};
```

When no entry has Chinese meaning (Tomoshi or Wiktionary) and the token is not a proper noun,
the lookup enqueues an AI gloss (high priority) and returns `aiGlossPending: true`; the client
re-requests every 3 s until it is false. `?generate=true` forces generation for proper nouns.

## Words & examples

| Method | Path | Body / query | Response |
|---|---|---|---|
| POST | `/words` | `AddWord` | `Word` (201 new, 200 existing — example appended) |
| GET | `/words` | `?pos=&level=&tag=&status=&sourceId=&q=&sort=recent\|difficulty\|kana&cursor=&limit=` | `Paged<Word>` |
| GET | `/words/{id}` | | `WordDetail` |
| PATCH | `/words/{id}` | `{ reading?, customMeaning?, mnemonic?, status?, tags?, pos?, verbClass? }` | `Word` |
| DELETE | `/words/{id}` | soft delete (also deletes its cards/examples) | 204 |
| POST | `/words/{id}/examples` | `{ text, surface, start, end, sourceId? }` | `Example` |
| PATCH | `/examples/{id}` | `{ translation }` | `Example` |
| POST | `/examples/{id}/translate` | re-run AI translation | `Example` (translationPending true) |
| DELETE | `/examples/{id}` | | 204 |
| POST | `/words/mark-known` | `{ level: JlptLevel }` — mark every JLPT-list word at that level known (creates words, no cards) | `{ created: number, updated: number }` |

```ts
type AddWord = {
  lemma: string; reading: string; pos: PosCategory; verbClass?: VerbClass; suru?: boolean;
  jmdictId?: number | null;
  sentence?: { text: string; surface: string; start: number; end: number; sourceId?: number };
  tags?: string[];
  cardTypes?: CardType[];   // default = user's defaultCardTypes
};
type WordDetail = { word: Word; examples: Example[]; cards: Card[]; lookup: LookupResult };
```

Adding a word queues the example's translation (low priority) and, if needed, an AI gloss.

## Reviews & sync

| Method | Path | Body / query | Response |
|---|---|---|---|
| GET | `/reviews/due` | `?limit=&kind=word\|grammar&pos=&level=&tag=&sourceId=&types=` | `{ cards: Card[]; words: Word[]; examples: Example[]; dueCount: number; newCount: number; userGrammar: UserGrammar[]; grammarPoints: GrammarPoint[]; grammarExamples: GrammarExample[] }` |
| POST | `/sync` | `SyncRequest` | `SyncResponse` |
| GET | `/reviews/stats` | `?days=30` | `Stats` |

```ts
type SyncRequest = {
  deviceId: string;
  since: string | null;        // serverTime from the previous sync; null = full download
  reviews: { clientId: string /* uuid */; cardId: number; rating: 1 | 2 | 3 | 4; reviewedAt: string; durationMs?: number }[];
};
type SyncResponse = {
  serverTime: string;
  accepted: string[];          // clientIds stored (duplicates are accepted idempotently)
  words: Word[]; examples: Example[]; cards: Card[];   // changed since `since` (incl. soft-deleted)
  settings: UserSettings;
  userGrammar: UserGrammar[]; grammarExamples: GrammarExample[];   // changed since `since`
  grammarPoints: GrammarPoint[];   // catalog entries of my library, new to the device or changed (e.g. Chinese ready)
};
type Stats = {
  daily: { date: string; reviews: number; again: number; newCards: number }[];
  retention: number;           // share of reviews with rating > 1 among Review-state cards
  totalWords: number; learning: number; known: number;
};
```

New cards per day are capped by `dailyNewLimit` for word cards and `dailyNewGrammarLimit` for
grammar cards (counted in the user's day, server uses UTC+9 unless the client sends `X-Timezone`
with an IANA name). `kind` restricts to word or grammar cards; `pos`/`tag` imply words only.

## Levels

| Method | Path | Response |
|---|---|---|
| GET | `/levels/progress` | `{ level: Exclude<JlptLevel,'beyond'>; total: number; inLibrary: number; known: number; grammarTotal: number; grammarInLibrary: number; grammarKnown: number }[]` |
| GET | `/levels/{level}/words?status=unlearned\|all&cursor=&limit=` | `Paged<LevelWord>` |

```ts
type LevelWord = { jmdictId: number; kanji: string | null; kana: string; zh: string[]; freqRank: number | null; inLibrary: boolean };
```

## Grammar

Catalog: hanabira.org grammar points (CC BY 4.0), N5–N1, imported with `import grammar`. Chinese
texts are translated by the local LLM in the background (`zh` null until then; show the English).

| Method | Path | Body / query | Response |
|---|---|---|---|
| GET | `/grammar` | `?level=&status=mine\|new\|learning\|known\|ignored\|unlearned\|all&q=&cursor=&limit=` (mine = in my library) | `Paged<GrammarListItem>` |
| GET | `/grammar/{id}` | | `GrammarDetail` |
| POST | `/grammar/{id}/add` | `{ sentence?: { text, spans: [start,end][] /* relative to text */, sourceId? }, cardTypes?: ('grammar_usage'\|'grammar_cloze')[] }` | `UserGrammar` (201 new, 200 existing — status back to learning, example appended) |
| POST | `/grammar/mark-known` | `{ level }` — every point of the level known (no cards) | `{ created, updated }` |
| PATCH | `/user-grammar/{id}` | `{ status?, note? }` | `UserGrammar` |
| DELETE | `/user-grammar/{id}` | soft delete (also its cards/examples) | 204 |
| POST | `/user-grammar/{id}/examples` | `{ text, spans, sourceId? }` | `GrammarExample` |
| DELETE | `/grammar-examples/{id}` | | 204 |
| POST | `/sentences/explain` | `{ text }` (≤ 300 chars) — local-LLM grammar analysis; post again to poll | `SentenceExplanation` |

```ts
type GrammarText = { zh: string | null; en: string | null };
type GrammarPoint = {
  id: number; level: JlptLevel; pattern: string; romaji: string | null;
  meaning: GrammarText; explanation: GrammarText; formation: GrammarText;
  zhPending: boolean;
  examples: { ja: string; en: string | null; spans: [number, number][] }[];  // spans within ja (may be empty)
  detectable: boolean;   // false: never detected in articles (no reliable rule, or too common) — still learnable
  updatedAt: string;
};
type GrammarListItem = { id: number; level: JlptLevel; pattern: string; meaningZh: string | null; meaningEn: string | null;
  detectable: boolean; status: WordStatus; userGrammarId: number | null };
type UserGrammar = { id: number; grammarId: number; status: Exclude<WordStatus, 'new'>; note: string | null;
  createdAt: string; updatedAt: string; deletedAt: string | null };
type GrammarExample = { id: number; userGrammarId: number; text: string; spans: [number, number][];
  translation: string | null; translationSource: 'custom' | 'ai' | null; translationPending: boolean;
  sourceId: number | null; updatedAt: string; deletedAt: string | null };
type GrammarDetail = { point: GrammarPoint; mine: UserGrammar | null; examples: GrammarExample[]; cards: Card[] };
type SentenceExplanation = {
  status: 'pending' | 'done' | 'failed';
  translation: string | null;
  points: { grammarId: number; level: JlptLevel; pattern: string; note: string }[];  // only catalog ids
  error: string | null;
};
```

Grammar cards: `grammar_usage` shows a sentence with the pattern highlighted (recall meaning and
use); `grammar_cloze` blanks the pattern out (recall the form). A cloze card is only created when a
sentence with located spans exists (mine or a published example). Sentences prefer my own examples.

## Audio

| Method | Path | Response |
|---|---|---|
| GET | `/tts/word/{wordId}` | `audio/wav` (cached; uses reading + pitch) |
| GET | `/tts/example/{exampleId}` | `audio/wav` (cached) |
| GET | `/tts/text?text=&reading=&voice=` | `audio/wav` for dictionary words not in the library (text ≤ 200 chars) |
| GET | `/tts/voices` | `{ id: number; speaker: string; style: string }[]` |

The UI must show the credit `VOICEVOX:<speaker>` wherever audio is played.

## Export

| Method | Path | Response |
|---|---|---|
| GET | `/export/csv` | `text/csv` (UTF-8 BOM): lemma, reading, pos, level, meaning, example, translation, tags |
| GET | `/export/anki` | `application/octet-stream` `.apkg` with recognition/recall note types |

## Admin (role `admin`)

| Method | Path | Body | Response |
|---|---|---|---|
| GET | `/admin/invites` | | `{ code, createdAt, expiresAt, maxUses, uses }[]` |
| POST | `/admin/invites` | `{ expiresInDays = 7, maxUses = 1 }` | invite |
| DELETE | `/admin/invites/{code}` | | 204 |
| GET | `/admin/users` | | `{ id, username, role, disabled, createdAt, wordCount, ocrToday, quota }[]` |
| PATCH | `/admin/users/{id}` | `{ role?, disabled?, quota?: { ocrPerDay?, storageMb? } }` | user |
| GET | `/admin/jobs` | `?status=` | `Job[]` (without result) |
| GET | `/admin/stats` | | `{ users, words, sources, queue: Record<string, number>, diskMb }` |

## Health

`GET /health` → `{ status: 'ok', db: boolean, voicevox: boolean, llm: boolean, ocr: boolean }` (no auth).
