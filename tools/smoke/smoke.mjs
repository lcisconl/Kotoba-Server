// End-to-end smoke test of the Kotoba API contract (docs/api.md).
// Usage: node tools/smoke/smoke.mjs <baseUrl> <adminUser> <adminPassword>
// Needs a migrated + imported database and an admin account. Creates test users and data.
if (process.argv.length < 5) {
  console.error('Usage: node tools/smoke/smoke.mjs <baseUrl> <adminUser> <adminPassword>');
  process.exit(2);
}
const base = process.argv[2].replace(/\/$/, '') + '/api';
const adminUser = process.argv[3];
const adminPass = process.argv[4];
const run = Date.now().toString(36);
let failures = 0;
const ok = (cond, label, extra = '') => {
  console.log(`${cond ? 'PASS' : 'FAIL'}  ${label}${extra ? '  ' + extra : ''}`);
  if (!cond) failures++;
};

async function call(method, path, { token, body, raw, headers } = {}) {
  const res = await fetch(base + path, {
    method,
    headers: {
      ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
      'X-Timezone': 'Asia/Tokyo',
      ...headers,
    },
    body: body !== undefined ? JSON.stringify(body) : undefined,
  });
  if (raw) return res;
  const text = await res.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* not json */ }
  return { status: res.status, json, text };
}

// ---- accounts --------------------------------------------------------------------------------
const health = await call('GET', '/health');
ok(health.status === 200 && health.json.db === true, 'GET /health', JSON.stringify(health.json));

const admin = await call('POST', '/auth/login', { body: { username: adminUser, password: adminPass, deviceName: 'smoke' } });
ok(admin.status === 200 && admin.json.user.role === 'admin', 'admin login');
const A = admin.json.accessToken;

const bad = await call('POST', '/auth/login', { body: { username: adminUser, password: 'wrong-password', deviceName: 'smoke' } });
ok(bad.status === 401 && bad.json.code === 'invalid_credentials', 'wrong password → invalid_credentials');

const invite = await call('POST', '/admin/invites', { token: A, body: { expiresInDays: 1, maxUses: 2 } });
ok(invite.status === 200 && invite.json.code, 'create invite', invite.json?.code);

const reg1 = await call('POST', '/auth/register', { body: { inviteCode: invite.json.code, username: `alice_${run}`, password: 'password-1', deviceName: 'phone' } });
ok(reg1.status === 200 && reg1.json.user.settings.dailyNewLimit === 20, 'register user 1');
const reg2 = await call('POST', '/auth/register', { body: { inviteCode: invite.json.code, username: `bob_${run}`, password: 'password-2', deviceName: 'phone' } });
ok(reg2.status === 200, 'register user 2');
const reg3 = await call('POST', '/auth/register', { body: { inviteCode: invite.json.code, username: `carol_${run}`, password: 'password-3', deviceName: 'phone' } });
ok(reg3.status === 400 && reg3.json.code === 'invite_invalid', 'invite used up → invite_invalid');
const dup = await call('POST', '/auth/register', { body: { inviteCode: 'NOPE', username: `alice_${run}`, password: 'password-1', deviceName: 'x' } });
ok(dup.status === 400, 'bad invite rejected');

let U1 = reg1.json.accessToken;
const U2 = reg2.json.accessToken;

// refresh rotation + reuse detection
const r1 = await call('POST', '/auth/refresh', { body: { refreshToken: reg1.json.refreshToken } });
ok(r1.status === 200 && r1.json.refreshToken !== reg1.json.refreshToken, 'refresh rotates the token');
const reuse = await call('POST', '/auth/refresh', { body: { refreshToken: reg1.json.refreshToken } });
ok(reuse.status === 401 && reuse.json.code === 'refresh_invalid', 'reusing a rotated refresh token is refused');
const afterReuse = await call('POST', '/auth/refresh', { body: { refreshToken: r1.json.refreshToken } });
ok(afterReuse.status === 401, 'reuse revoked the whole session');
const relogin = await call('POST', '/auth/login', { body: { username: `alice_${run}`, password: 'password-1', deviceName: 'phone' } });
U1 = relogin.json.accessToken;

const noAuth = await call('GET', '/me');
ok(noAuth.status === 401 && noAuth.json.code === 'token_expired', 'no token → 401 token_expired');
const me = await call('GET', '/me', { token: U1 });
ok(me.status === 200 && me.json.username === `alice_${run}`, 'GET /me');
const settings = await call('PATCH', '/me/settings', { token: U1, body: { myLevel: 'N4', dailyNewLimit: 15 } });
ok(settings.status === 200 && settings.json.myLevel === 'N4' && settings.json.dailyNewLimit === 15, 'PATCH /me/settings');
const clear = await call('PATCH', '/me/settings', { token: U1, body: { myLevel: null } });
ok(clear.json?.myLevel === null && clear.json.dailyNewLimit === 15, 'PATCH myLevel=null keeps other settings');
const nonAdmin = await call('GET', '/admin/users', { token: U1 });
ok(nonAdmin.status === 403, 'non-admin → 403 on /admin');

// ---- analysis ------------------------------------------------------------------------------
const text = '私は毎日日本語を勉強しています。今日は天気がいいので、公園へ散歩に行きました。\n国家公務員試験の取り扱い説明書を読んだ。';
const an = await call('POST', '/analyze/text', { token: U1, body: { text, title: '测试文章' } });
ok(an.status === 200 && an.json.source?.id > 0, 'POST /analyze/text', `sentences=${an.json?.sentences?.length}`);
const tokens = an.json.sentences.flatMap((s) => s.tokens);
const study = tokens.find((t) => t.lemma === '勉強');
ok(study && study.text === '勉強しています' && study.suru && study.level === 'N5' && study.jmdictId === 1512670, '勉強しています chunk', JSON.stringify(study && { text: study.text, level: study.level, jmdictId: study.jmdictId }));
ok(tokens.every((t) => text.slice(t.start, t.end) === t.text), 'token offsets match the text');
const sanpo = tokens.find((t) => t.lemma === '散歩');
ok(sanpo && sanpo.ruby.some((r) => r.r === 'さんぽ'), '散歩 furigana');
const komuin = tokens.find((t) => t.lemma === '国家公務員');
ok(komuin && komuin.parts?.length >= 2, '国家公務員 merged with parts');
ok(an.json.difficulty.tokenCount > 5 && an.json.difficulty.coverage === 0, 'difficulty computed', JSON.stringify(an.json.difficulty));
const sourceId = an.json.source.id;

// ---- dictionary ----------------------------------------------------------------------------
const lk = await call('GET', `/dict/lookup?lemma=${encodeURIComponent('食べる')}&reading=${encodeURIComponent('たべる')}`, { token: U1 });
ok(lk.status === 200 && lk.json.entries[0]?.senses[0]?.zh.includes('吃'), 'lookup 食べる has Tomoshi zh', JSON.stringify(lk.json?.entries[0]?.senses[0]));
ok(lk.json.examples.length > 0, 'lookup has Tatoeba examples', String(lk.json?.examples?.length));
ok(lk.json.kanji[0]?.literal === '食', 'lookup has kanji info');
ok(Array.isArray(lk.json.entries[0]?.pitch), 'lookup has pitch', JSON.stringify(lk.json?.entries[0]?.pitch));
const search = await call('GET', `/dict/search?q=${encodeURIComponent('たべ')}&limit=5`, { token: U1 });
ok(search.status === 200 && search.json.length > 0, 'dict search prefix');

// ---- words -----------------------------------------------------------------------------------
const sentence = an.json.sentences[1];
const add = await call('POST', '/words', {
  token: U1,
  body: {
    lemma: '散歩', reading: 'さんぽ', pos: 'noun', suru: true,
    sentence: { text: sentence.text, surface: '散歩', start: sentence.text.indexOf('散歩'), end: sentence.text.indexOf('散歩') + 2, sourceId },
  },
});
ok(add.status === 201 && add.json.meaning.source === 'tomoshi' && add.json.level, 'POST /words (201)', JSON.stringify(add.json?.meaning));
const wordId = add.json.id;
const again = await call('POST', '/words', { token: U1, body: { lemma: '散歩', reading: 'さんぽ', pos: 'noun' } });
ok(again.status === 200 && again.json.id === wordId, 'adding again → 200 same word');
const detail = await call('GET', `/words/${wordId}`, { token: U1 });
ok(detail.status === 200 && detail.json.cards.length === 2 && detail.json.examples.length === 1, 'word detail: 2 cards, 1 example');
ok(detail.json.examples[0].translationPending === true, 'example translation queued');
const patched = await call('PATCH', `/words/${wordId}`, { token: U1, body: { tags: ['日常', '动作'], mnemonic: '散步' } });
ok(patched.json?.tags?.length === 2 && patched.json.mnemonic === '散步', 'PATCH /words');
const list = await call('GET', `/words?tag=${encodeURIComponent('日常')}`, { token: U1 });
ok(list.json?.items?.length === 1, 'GET /words?tag');
const bySource = await call('GET', `/words?sourceId=${sourceId}`, { token: U1 });
ok(bySource.json?.items?.length === 1, 'GET /words?sourceId');
const reread = await call('GET', `/sources/${sourceId}`, { token: U1 });
const sanpo2 = reread.json.sentences.flatMap((s) => s.tokens).find((t) => t.lemma === '散歩');
ok(sanpo2?.status === 'learning' && sanpo2.wordId === wordId, 'source re-read shows status learning');

// ---- RLS isolation -------------------------------------------------------------------------
const other = await call('GET', `/words/${wordId}`, { token: U2 });
ok(other.status === 404, 'user 2 cannot read user 1 word');
const otherSrc = await call('GET', `/sources/${sourceId}`, { token: U2 });
ok(otherSrc.status === 404, 'user 2 cannot read user 1 source');
const otherList = await call('GET', '/words', { token: U2 });
ok(otherList.json.items.length === 0, 'user 2 word list is empty');

// ---- sync & reviews ------------------------------------------------------------------------
const full = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: null, reviews: [] } });
ok(full.status === 200 && full.json.cards.length === 2 && full.json.words.length === 1, 'full sync download');
const card = full.json.cards.find((c) => c.type === 'recognition');
const t0 = new Date(Date.now() - 60_000).toISOString();
const reviews = [
  { clientId: crypto.randomUUID(), cardId: card.id, rating: 3, reviewedAt: t0 },
  { clientId: crypto.randomUUID(), cardId: card.id, rating: 3, reviewedAt: new Date(Date.parse(t0) + 10 * 60_000).toISOString() },
];
const s1 = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: full.json.serverTime, reviews } });
const synced = s1.json.cards.find((c) => c.id === card.id);
ok(s1.status === 200 && s1.json.accepted.length === 2 && synced?.reps === 2 && synced.state === 2 && synced.scheduledDays === 2, 'sync pushes reviews, server replays FSRS', JSON.stringify(synced && { reps: synced.reps, state: synced.state, scheduledDays: synced.scheduledDays, dueAt: synced.dueAt }));
const s2 = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: s1.json.serverTime, reviews } });
const synced2 = s2.json.cards.find((c) => c.id === card.id);
ok(s2.json.accepted.length === 2 && (!synced2 || synced2.reps === 2), 'duplicate sync is idempotent');
const due = await call('GET', '/reviews/due', { token: U1 });
ok(due.status === 200 && due.json.newCount === 1, 'GET /reviews/due', `due=${due.json?.dueCount} new=${due.json?.newCount}`);
const stats = await call('GET', '/reviews/stats?days=7', { token: U1 });
ok(stats.status === 200 && stats.json.daily.length === 7 && stats.json.daily.at(-1).reviews === 2 && stats.json.daily.at(-1).newCards === 1, 'GET /reviews/stats', JSON.stringify(stats.json?.daily?.at(-1)));

// ---- levels ----------------------------------------------------------------------------------
const prog = await call('GET', '/levels/progress', { token: U1 });
ok(prog.status === 200 && prog.json.length === 5 && prog.json[0].total > 600, 'GET /levels/progress', JSON.stringify(prog.json?.[0]));
const lw = await call('GET', '/levels/N5/words?status=unlearned&limit=5', { token: U1 });
ok(lw.status === 200 && lw.json.items.length === 5 && lw.json.nextCursor, 'GET /levels/N5/words', JSON.stringify(lw.json?.items?.[0]));
const mk = await call('POST', '/words/mark-known', { token: U2, body: { level: 'N5' } });
ok(mk.status === 200 && mk.json.created > 600, 'mark N5 known (user 2)', JSON.stringify(mk.json));
const prog2 = await call('GET', '/levels/progress', { token: U2 });
ok(prog2.json[0].known === prog2.json[0].total, 'user 2 N5 fully known');

// ---- grammar ---------------------------------------------------------------------------------
const gtext = 'この本を読んだことがありますか。雨が降っていたので、出かけるのをやめようと思った。';
const gan = await call('POST', '/analyze/text', { token: U1, body: { text: gtext } });
const hits = gan.json?.sentences?.flatMap((s) => s.grammar ?? []) ?? [];
const takoto = hits.find((h) => h.pattern.includes('ことがある'));
ok(gan.status === 200 && takoto && gtext.slice(takoto.spans[0][0], takoto.spans.at(-1)[1]).startsWith('だこと') && takoto.status === 'new',
  'analyze detects 〜たことがある', JSON.stringify(takoto));
ok(hits.some((h) => h.pattern.includes('ようと思う')), 'analyze detects 〜ようと思う', hits.map((h) => h.pattern).join(' / '));
const gdiff = gan.json?.difficulty;
ok(gdiff?.grammarCount === hits.length && gdiff.grammarSuggestedLevel && gdiff.overallLevel, 'grammar difficulty',
  JSON.stringify({ grammar: gdiff?.grammarSuggestedLevel, words: gdiff?.suggestedLevel, overall: gdiff?.overallLevel }));
const glist = await call('GET', '/grammar?level=N4&limit=5', { token: U1 });
ok(glist.status === 200 && glist.json.items.length === 5 && glist.json.nextCursor && glist.json.items.every((i) => i.level === 'N4' && i.status === 'new'), 'GET /grammar?level=N4');
const gq = await call('GET', `/grammar?q=${encodeURIComponent('ことがある')}`, { token: U1 });
ok(gq.json?.items?.some((i) => i.id === takoto?.grammarId), 'grammar search');
const gd = await call('GET', `/grammar/${takoto.grammarId}`, { token: U1 });
ok(gd.status === 200 && gd.json.point.examples.length > 0 && gd.json.point.examples[0].spans.length > 0 && gd.json.mine === null && gd.json.point.detectable,
  'GET /grammar/{id}', gd.json?.point?.pattern);
const gsent = gan.json.sentences[0];
const gadd = await call('POST', `/grammar/${takoto.grammarId}/add`, {
  token: U1,
  body: { sentence: { text: gsent.text, spans: takoto.spans.map(([s, e]) => [s - gsent.start, e - gsent.start]), sourceId: gan.json.source.id } },
});
ok(gadd.status === 201 && gadd.json.status === 'learning', 'POST /grammar/{id}/add', JSON.stringify(gadd.json));
const gd2 = await call('GET', `/grammar/${takoto.grammarId}`, { token: U1 });
ok(gd2.json.mine?.id === gadd.json.id && gd2.json.examples.length === 1 && gd2.json.examples[0].translationPending
  && gd2.json.cards.map((c) => c.type).sort().join() === 'grammar_cloze,grammar_usage', 'grammar detail: 2 cards, 1 example');
const gagain = await call('POST', `/grammar/${takoto.grammarId}/add`, { token: U1, body: {} });
ok(gagain.status === 200 && gagain.json.id === gadd.json.id, 'adding grammar again → 200 same row');
const gre = await call('GET', `/sources/${gan.json.source.id}`, { token: U1 });
const takoto2 = gre.json.sentences.flatMap((s) => s.grammar).find((h) => h.grammarId === takoto.grammarId);
ok(takoto2?.status === 'learning' && takoto2.userGrammarId === gadd.json.id, 'source re-read shows grammar status');
const gpatch = await call('PATCH', `/user-grammar/${gadd.json.id}`, { token: U1, body: { note: '经历' } });
ok(gpatch.status === 200 && gpatch.json.note === '经历', 'PATCH /user-grammar');
const gother = await call('PATCH', `/user-grammar/${gadd.json.id}`, { token: U2, body: { note: 'x' } });
ok(gother.status === 404, 'user 2 cannot touch user 1 grammar');
const gdue = await call('GET', '/reviews/due?kind=grammar', { token: U1 });
ok(gdue.status === 200 && gdue.json.cards.length === 2 && gdue.json.cards.every((c) => c.userGrammarId === gadd.json.id && c.wordId === null)
  && gdue.json.grammarPoints.length === 1 && gdue.json.userGrammar.length === 1 && gdue.json.grammarExamples.length === 1, 'GET /reviews/due?kind=grammar');
const gset = await call('PATCH', '/me/settings', { token: U1, body: { dailyNewGrammarLimit: 1, grammarUnderline: true } });
ok(gset.status === 200 && gset.json.dailyNewGrammarLimit === 1 && gset.json.grammarUnderline === true, 'grammar settings');
const gdue1 = await call('GET', '/reviews/due?kind=grammar', { token: U1 });
ok(gdue1.json.cards.length === 1 && gdue1.json.newCount === 1, 'separate daily new-grammar limit');
const gfull = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: null, reviews: [] } });
ok(gfull.json.userGrammar.length === 1 && gfull.json.grammarExamples.length === 1 && gfull.json.grammarPoints.length === 1
  && gfull.json.cards.filter((c) => c.userGrammarId).length === 2, 'full sync includes grammar');
const gcard = gdue.json.cards[0];
const gs1 = await call('POST', '/sync', {
  token: U1,
  body: { deviceId: 'smoke-device', since: gfull.json.serverTime, reviews: [{ clientId: crypto.randomUUID(), cardId: gcard.id, rating: 3, reviewedAt: new Date().toISOString() }] },
});
ok(gs1.json.cards.some((c) => c.id === gcard.id && c.reps === 1), 'grammar card reviewed via sync');
const gprog = await call('GET', '/levels/progress', { token: U1 });
ok(gprog.json.find((p) => p.level === takoto.level)?.grammarInLibrary === 1 && gprog.json[0].grammarTotal > 100, 'levels progress counts grammar', JSON.stringify(gprog.json?.[0]));
const gmk = await call('POST', '/grammar/mark-known', { token: U2, body: { level: 'N5' } });
const gprog2 = await call('GET', '/levels/progress', { token: U2 });
ok(gmk.status === 200 && gmk.json.created > 100 && gprog2.json[0].grammarKnown === gprog2.json[0].grammarTotal, 'mark N5 grammar known (user 2)', JSON.stringify(gmk.json));
const gex = await call('POST', '/sentences/explain', { token: U1, body: { text: gsent.text } });
ok(gex.status === 200 && ['pending', 'done', 'failed'].includes(gex.json.status), 'POST /sentences/explain', gex.json?.status);
const gdel = await call('DELETE', `/user-grammar/${gadd.json.id}`, { token: U1 });
const gs2 = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: gs1.json.serverTime, reviews: [] } });
ok(gdel.status === 204 && gs2.json.userGrammar.some((g) => g.id === gadd.json.id && g.deletedAt)
  && gs2.json.cards.filter((c) => c.userGrammarId === gadd.json.id).every((c) => c.deletedAt), 'grammar delete → soft delete in delta sync');

// ---- export ----------------------------------------------------------------------------------
const csv = await call('GET', '/export/csv', { token: U1, raw: true });
const csvBytes = new Uint8Array(await csv.arrayBuffer());
const csvText = new TextDecoder().decode(csvBytes);
ok(csv.status === 200 && csvBytes[0] === 0xef && csvBytes[1] === 0xbb && csvBytes[2] === 0xbf && csvText.includes('散歩'), 'GET /export/csv (UTF-8 BOM)');
const apkg = await call('GET', '/export/anki', { token: U1, raw: true });
const bytes = new Uint8Array(await apkg.arrayBuffer());
ok(apkg.status === 200 && bytes[0] === 0x50 && bytes[1] === 0x4b && bytes.length > 1000, 'GET /export/anki (zip)', `${bytes.length} bytes`);

// ---- admin -------------------------------------------------------------------------------------
const users = await call('GET', '/admin/users', { token: A });
const alice = users.json?.find((u) => u.username === `alice_${run}`);
ok(alice?.wordCount === 1, 'admin users with word counts');
const astats = await call('GET', '/admin/stats', { token: A });
ok(astats.status === 200 && astats.json.users >= 3, 'admin stats', JSON.stringify(astats.json));
const jobs = await call('GET', '/admin/jobs', { token: A });
ok(jobs.status === 200 && Array.isArray(jobs.json), 'admin jobs', `${jobs.json?.length} jobs`);

// ---- misc ------------------------------------------------------------------------------------
const tts = await call('GET', '/tts/voices', { token: U1 });
ok(tts.status === 503 || tts.status === 200, 'tts voices answers (503 when VOICEVOX is down)', String(tts.status));
const big = await call('POST', '/analyze/text', { token: U1, body: { text: 'あ'.repeat(50_001) } });
ok(big.status === 400 && big.json.code === 'validation', 'text over 50 000 chars → validation');
const ssrf = await call('POST', '/analyze/url', { token: U1, body: { url: 'http://127.0.0.1:18090/healthz' } });
ok(ssrf.status === 422, 'URL import to a private address is refused', ssrf.json?.detail);
const del = await call('DELETE', `/words/${wordId}`, { token: U1 });
const s3 = await call('POST', '/sync', { token: U1, body: { deviceId: 'smoke-device', since: s1.json.serverTime, reviews: [] } });
ok(del.status === 204 && s3.json.words.some((w) => w.id === wordId && w.deletedAt), 'delete → soft delete visible in delta sync');

console.log(failures === 0 ? '\nALL PASSED' : `\n${failures} FAILED`);
process.exit(failures === 0 ? 0 : 1);
