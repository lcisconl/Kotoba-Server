// Golden fixtures for Kotoba.Srs: ts-fsrs 6.0.1 with exactly the options from docs/api.md.
import { writeFileSync, mkdirSync } from 'node:fs';
import { dirname } from 'node:path';
import { DefaultScheduler } from 'ts-fsrs';

const out = process.argv[2] ?? 'fsrs6-golden.json';
const scheduler = await DefaultScheduler({
  version: 'FSRS-6', enableFuzz: false, enableShortTerm: true,
  learningSteps: ['1m', '10m'], relearningSteps: ['10m'], desiredRetention: 0.9, maximumInterval: 36500,
});

// Deterministic PRNG (mulberry32).
let seed = 20261205;
const rand = () => { let t = (seed += 0x6d2b79f5); t = Math.imul(t ^ (t >>> 15), t | 1); t ^= t + Math.imul(t ^ (t >>> 7), t | 61); return ((t ^ (t >>> 14)) >>> 0) / 4294967296; };
const pick = (arr) => arr[Math.floor(rand() * arr.length)];
const MIN = 60_000, HOUR = 3_600_000, DAY = 86_400_000;

const ser = (c) => ({
  dueAt: c.dueAt.getTime(), lastReviewAt: c.lastReviewAt ? c.lastReviewAt.getTime() : null,
  stability: c.stability, difficulty: c.difficulty, state: c.state, scheduleStatus: c.scheduleStatus,
  learningStep: c.learningStep, scheduledDays: c.scheduledDays, reps: c.reps, lapses: c.lapses,
});

function nextTime(card, prev, style) {
  const due = card.dueAt.getTime();
  switch (style) {
    case 'onDue': return Math.max(prev, due);
    case 'early': return Math.max(prev, prev + Math.floor((due - prev) * rand() * 0.9));
    case 'late': return Math.max(prev, due) + Math.floor(rand() * 40 * DAY);
    case 'veryLate': return Math.max(prev, due) + Math.floor((100 + rand() * 900) * DAY);
    case 'same': return prev;
    case 'subDay': return prev + Math.floor(rand() * 20 * HOUR);
    case 'minutes': return prev + Math.floor(rand() * 30 * MIN) + 1;
    case 'midnight': { // just before / after a UTC midnight
      const base = Math.max(prev, due);
      const midnight = Math.ceil(base / DAY) * DAY;
      return midnight + (rand() < 0.5 ? -1 - Math.floor(rand() * 5 * MIN) : Math.floor(rand() * 5 * MIN));
    }
  }
}

const styles = ['onDue', 'onDue', 'early', 'late', 'veryLate', 'same', 'subDay', 'minutes', 'midnight'];
const sequences = [];
for (let s = 0; s < 2400; s++) {
  const created = Date.UTC(2024, 0, 1) + Math.floor(rand() * 900 * DAY) + Math.floor(rand() * DAY);
  const cardId = 1000 + s;
  let card = scheduler.newCard({ now: new Date(created), cardId });
  let t = created;
  const reviews = [];
  const len = 1 + Math.floor(rand() * 14);
  for (let i = 0; i < len; i++) {
    t = nextTime(card, t, pick(styles));
    const r = rand();
    const rating = r < 0.15 ? 1 : r < 0.3 ? 2 : r < 0.85 ? 3 : 4;
    const res = scheduler.review({ card, grade: rating, now: new Date(t) });
    card = res.card;
    reviews.push({ rating, at: t, expected: ser(card) });
  }
  sequences.push({ cardId, createdAt: created, reviews });
}

// Upstream-style vector: Good every time on due, as in ts-fsrs's own specs.
mkdirSync(dirname(out), { recursive: true });
writeFileSync(out, JSON.stringify({ generator: 'ts-fsrs 6.0.1 DefaultScheduler FSRS-6', options: 'fuzz off, short-term on, steps 1m/10m, relearn 10m, retention 0.9, max 36500', sequences }));
console.log(`wrote ${sequences.length} sequences, ${sequences.reduce((n, s) => n + s.reviews.length, 0)} reviews to ${out}`);
