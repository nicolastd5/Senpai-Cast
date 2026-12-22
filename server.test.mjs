// Rodar: node --test
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync } from 'node:fs';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, before, test } from 'node:test';
import { Auth, applyUpdate, Castor, animefireAnimeId, createApp, ifProject, parseEpisodes, parseLink, sourceFor, wpSite } from './server.mjs';

const dir = mkdtempSync(path.join(tmpdir(), 'midiatv-'));
const file = path.join(dir, 'senha.json');
const calls = [];
const castor = {
  device: { name: 'TV' }, cast: null, refreshTv() {},
  async start(...a) { calls.push(['cast', ...a]); },
  async control(a, p) { calls.push([a, p]); },
};
const auth = new Auth(file);
const app = createApp({ castor, auth, page: () => '<html>' });
let port;
before(() => new Promise((r) => app.listen(0, '127.0.0.1', () => { port = app.address().port; r(); })));
after(() => { app.close(); rmSync(dir, { recursive: true }); });

function send(url, { body, cookie, origin, host, type = 'application/json' } = {}) {
  host ??= `127.0.0.1:${port}`;
  const headers = { Host: host, 'Content-Type': type, Origin: origin ?? `http://${host}` };
  if (cookie) headers.Cookie = cookie;
  return new Promise((resolve, reject) => {
    const req = http.request({ port, host: '127.0.0.1', path: url, method: body === undefined ? 'GET' : 'POST', headers }, async (res) => {
      let raw = '';
      for await (const c of res) raw += c;
      resolve({ status: res.statusCode, body: raw, cookie: res.headers['set-cookie']?.[0].split(';')[0] });
    });
    req.on('error', reject);
    req.end(body === undefined ? undefined : JSON.stringify(body));
  });
}

test('senha, bloqueios e comandos', async () => {
  assert.match((await send('/api/state')).body, /"setup":"here"/);
  assert.equal((await send('/api/cast', { body: { url: 'https://a.com' } })).status, 401);
  assert.equal((await send('/api/setup', { body: { password: '123' } })).status, 400);
  assert.equal((await send('/api/setup', { body: { password: '12a4' } })).status, 400);
  assert.equal((await send('/api/setup', { body: { password: '4821' }, origin: 'http://mal.com' })).status, 403);
  assert.equal((await send('/api/state', { host: 'mal.com' })).status, 403);

  const { cookie, status } = await send('/api/setup', { body: { password: '4821' } });
  assert.equal(status, 200);
  assert.deepEqual(Object.keys(JSON.parse(readFileSync(file, 'utf8'))), ['salt', 'hash', 'secret']);
  assert.equal((await send('/api/setup', { body: { password: '1111' } })).status, 409);

  assert.match((await send('/api/state')).body, /"login":true/);
  assert.equal((await send('/api/stop', { body: {} })).status, 401);
  assert.equal((await send('/api/stop', { body: {}, cookie: `midiatv=${'0'.repeat(64)}` })).status, 401);

  assert.equal((await send('/api/cast', { body: { url: 'file:///c:/x' }, cookie })).status, 400);
  assert.equal((await send('/api/seek', { body: { position: 'x' }, cookie })).status, 400);
  assert.equal((await send('/api/stop', { body: {}, cookie, type: 'text/plain' })).status, 415);
  assert.deepEqual(calls, []);
  assert.equal((await send('/api/cast', { body: { url: ' https://a.com/v ' }, cookie })).status, 200);
  assert.equal((await send('/api/seek', { body: { position: 42 }, cookie })).status, 200);
  assert.deepEqual(calls, [['cast', 'https://a.com/v'], ['seek', 42]]);

  assert.equal((await send('/api/login', { body: { password: '4821' } })).cookie, cookie);
  for (let i = 0; i < 5; i++) assert.equal((await send('/api/login', { body: { password: '0000' } })).status, 401);
  assert.equal((await send('/api/login', { body: { password: '4821' } })).status, 429);
});

test('links', () => {
  assert.equal(parseLink('https://a.com/x'), 'https://a.com/x');
  for (const bad of ['', 'a.com', 'javascript:alert(1)', null]) assert.equal(parseLink(bad), null);
  assert.ok(sourceFor('https://a.com/v.MP4?t=1').stream);
  assert.ok(sourceFor('https://a.com/watch?f=v.mp4').pages);
});

test('estado do Castor', () => {
  const c = { phase: 'connecting' };
  applyUpdate(c, { status: { casting: { playhead: { position: '12.5s', duration: '1440s' } } } });
  assert.deepEqual([c.phase, c.position, c.duration, c.paused], ['casting', 12.5, 1440, false]);
  const log = console.error; console.error = () => {};
  applyUpdate(c, { ended: { failed: { code: 'FAILURE_CODE_EXTRACTION_FAILED', message: 'x' } } });
  console.error = log;
  assert.equal(c.phase, 'failed');
  assert.match(c.error, /DRM/);
});

test('fluxo do Castor com mensagens partidas', async () => {
  const frame = (o, flag = 0) => { const b = Buffer.from(JSON.stringify(o)); const h = Buffer.alloc(5); h[0] = flag; h.writeUInt32BE(b.length, 1); return Buffer.concat([h, b]); };
  const all = Buffer.concat([frame({ status: { extracting: {} } }), frame({ ended: { completed: {} } }), frame({}, 2)]);
  const k = new Castor('');
  k.request = async () => ({ body: (async function* () { for (let i = 0; i < all.length; i += 7) yield all.subarray(i, i + 7); })() });
  const c = { id: 'x', phase: 'connecting' };
  await k.watch(c);
  assert.equal(c.phase, 'ended');
});

test('Castor: contrato da API (ListDevices, Watch streaming, seek em Duration)', async () => {
  const k = new Castor('');
  const seen = [];
  k.request = async (m, msg, streaming = false) => {
    seen.push([m, msg, streaming]);
    if (m === 'CastService/Watch') return { body: (async function* () {})() };
    return { json: async () => ({ devices: [] }) };
  };
  await k.findTv();
  k.cast = { id: 'c1', phase: 'casting' };
  await k.control('seek', 42);
  await k.watch(k.cast);
  assert.deepEqual(seen, [
    ['DeviceService/ListDevices', {}, false],
    ['CastService/Seek', { castId: 'c1', position: '42s' }, false],
    ['CastService/Watch', { castId: 'c1' }, true],
  ]);
});

test('link de anime do AnimeFire', () => {
  assert.equal(animefireAnimeId('https://animefire.one/anime/5JgvdCJODUa'), '5JgvdCJODUa');
  assert.equal(animefireAnimeId('https://animefire.one/anime/V2Q_qcvaKhb'), 'V2Q_qcvaKhb');
  assert.equal(animefireAnimeId('https://www.animefire.one/anime/abc123/?x=1'), 'abc123');
  for (const bad of ['https://animefire.one/animes', 'https://animefire.one/anime/', 'https://animefire.one.evil.com/anime/abc', 'https://evil.com/anime/abc'])
    assert.equal(animefireAnimeId(bad), null);
});

test('AnimeFire: lista de episódios e envio do escolhido', async (t) => {
  calls.length = 0;
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const api = {
    '/anime/abc123': { data: { hero: { titles: { BR: 'Anime Teste' } }, episodes: [
      { id: 'ep1', season: 1, number: 1, title: 'Começo', audio: 'Legendado', synopsis: 'não vai junto' },
      { id: 'ep2', season: 2, number: 1, title: 'Novo', audio: 'Dublado' },
    ] } },
    '/episode/ep1': { data: { streams: [
      { is_offline: true, url: 'https://cdn.example/fora.jpg' },
      { is_offline: false, url: 'https://cdn.example/i/tok/h.jpg' },
    ] } },
  };
  global.fetch = async (url) => {
    const u = new URL(url);
    assert.equal(u.origin, 'https://api.animefire.one');
    assert.equal(u.searchParams.get('v'), '3');
    const body = api[u.pathname];
    return { ok: !!body, status: body ? 200 : 404, json: async () => body ?? {} };
  };
  const cookie = `midiatv=${auth.cookie()}`;
  const link = 'https://animefire.one/anime/abc123';

  const r = await send('/api/cast', { body: { url: link }, cookie });
  assert.equal(r.status, 200);
  assert.deepEqual(JSON.parse(r.body).choose, { title: 'Anime Teste', episodes: [
    { id: 'ep1', season: 1, number: 1, title: 'Começo', audio: 'Legendado' },
    { id: 'ep2', season: 2, number: 1, title: 'Novo', audio: 'Dublado' },
  ] });
  assert.equal(calls.length, 0);

  assert.equal((await send('/api/cast', { body: { url: link, episode: '../x' }, cookie })).status, 400);
  assert.match((await send('/api/cast', { body: { url: link, episode: 'zzz' }, cookie })).body, /Não achei isso no AnimeFire/);
  assert.equal((await send('/api/cast', { body: { url: 'https://animefire.one/animes' }, cookie })).status, 400);

  assert.equal((await send('/api/cast', { body: { url: link, episode: 'ep1' }, cookie })).status, 200);
  assert.deepEqual(calls, [['cast', link, 'https://cdn.example/i/tok/h.jpg']]);
});

test('Castor: stream resolvido vai direto, sem scraping', async () => {
  const k = new Castor('');
  let sent;
  k.findTv = async () => ({ id: 'tv1' });
  k.call = async (m, msg) => { sent = msg; return { castId: 'c1' }; };
  k.watch = async () => {};
  await k.start('https://animefire.one/anime/abc123', 'https://cdn.example/i/tok/h.jpg');
  assert.deepEqual(sent.source, { stream: { url: 'https://cdn.example/i/tok/h.jpg' } });
  assert.equal(k.cast.url, 'https://animefire.one/anime/abc123');
});

test('sites WordPress: detecção de links', () => {
  assert.equal(wpSite('https://animesonlinecc.to/anime/rakudai-kishi-no-cavalry/').type, 'anime');
  assert.equal(wpSite('https://animesonlinecc.to/anime/rakudai-kishi-no-cavalry/').slug, 'rakudai-kishi-no-cavalry');
  assert.equal(wpSite('https://www.animesonlinecc.to/anime/x/').site.name, 'AnimesOnline');
  const ep = wpSite('https://animesonline.cloud/episodio/black-clover-2nd-season-episodio-01');
  assert.equal(ep.type, 'episode');
  assert.equal(ep.slug, 'black-clover-2nd-season-episodio-01');
  assert.equal(ep.site.name, 'AnimesOnline.cloud');
  for (const bad of ['https://animesonlinecc.to/', 'https://animesonlinecc.to/genero/acao/', 'https://evil.com/anime/x', 'https://animesonlinecc.to.evil.com/anime/x'])
    assert.equal(wpSite(bad), null);
});

test('parser de episódios: layout li e layout episode-card', () => {
  const li = `<meta property="og:title" content="Anime Teste Online"><div id="seasons"><div class="se-c"><div class="se-q"><span class="se-t se-o">1</span></div><ul class="episodios">
<li><div class="imagen"><a href="https://animesonlinecc.to/episodio/anime-teste-episodio-1/"><img></a></div><div class="numerando">Ep - 1</div><div class="episodiotitle"> <a href="https://animesonlinecc.to/episodio/anime-teste-episodio-1/">Episodio 1</a></div></li>
<li><div class="numerando">Ep - 2</div><div class="episodiotitle"> <a href="https://animesonlinecc.to/episodio/anime-teste-episodio-2/">Episodio 2</a></div></li></ul></div></div>`;
  assert.deepEqual(parseEpisodes(li, 'https://animesonlinecc.to'), [
    { id: 'https://animesonlinecc.to/episodio/anime-teste-episodio-1/', season: 1, number: 1, title: null },
    { id: 'https://animesonlinecc.to/episodio/anime-teste-episodio-2/', season: 1, number: 2, title: null },
  ]);
  const card = `<div id='seasons'><div class='se-c'><div class='se-q'><span class='se-t se-o'>2</span></div><div class='episodios-grid'>
<div class='episode-card' data-episode-number='1' data-episode-title='Episódio 01 - Começa a Guerra'><a href='https://animesonline.cloud/episodio/black-clover-episodio-01'><img></a></div>
<div class='episode-card' data-episode-number='2' data-episode-title='Episódio 02 - Segundo'><a href='https://animesonline.cloud/episodio/black-clover-episodio-02'><img></a></div></div></div></div>`;
  assert.deepEqual(parseEpisodes(card, 'https://animesonline.cloud'), [
    { id: 'https://animesonline.cloud/episodio/black-clover-episodio-01', season: 2, number: 1, title: 'Começa a Guerra' },
    { id: 'https://animesonline.cloud/episodio/black-clover-episodio-02', season: 2, number: 2, title: 'Segundo' },
  ]);
});

test('AnimesOnline: lista, episódio escolhido e link direto de episódio', async (t) => {
  calls.length = 0;
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const animeUrl = 'https://animesonlinecc.to/anime/anime-teste/';
  const ep1 = 'https://animesonlinecc.to/episodio/anime-teste-episodio-1/';
  const gv = (itag) => `https://rr1---sn-test.googlevideo.com/videoplayback?expire=1&itag=${itag}&ip=1.2.3.4`;
  const animeHtml = `<meta property="og:title" content="Anime Teste Online"><div id="seasons"><div class="se-c"><div class="se-q"><span class="se-t se-o">1</span></div><ul class="episodios"><li><div class="numerando">Ep - 1</div><div class="episodiotitle"> <a href="${ep1}">Episodio 1</a></div></li></ul></div></div>`;
  const epHtml = '<iframe class="metaframe" src="https://www.blogger.com/video.g?token=TOK"></iframe>';
  const bloggerHtml = `<script>var c="{&quot;formats&quot;:[{&quot;itag&quot;:18,&quot;url&quot;:&quot;${gv(18).replace(/=/g, '\\u003d').replace(/&/g, '\\u0026')}&quot;},{&quot;itag&quot;:22,&quot;url&quot;:&quot;${gv(22).replace(/=/g, '\\u003d').replace(/&/g, '\\u0026')}&quot;}]}";</script>`;
  global.fetch = async (url) => {
    const u = new URL(url);
    let body;
    if (u.hostname === 'animesonlinecc.to' && u.pathname.startsWith('/anime/')) body = animeHtml;
    else if (u.hostname === 'animesonlinecc.to' && u.pathname.startsWith('/episodio/')) body = epHtml;
    else if (u.hostname === 'www.blogger.com') body = bloggerHtml;
    return { ok: !!body, status: body ? 200 : 404, text: async () => body ?? '' };
  };
  const cookie = `midiatv=${auth.cookie()}`;

  const r = await send('/api/cast', { body: { url: animeUrl }, cookie });
  assert.equal(r.status, 200);
  assert.deepEqual(JSON.parse(r.body).choose, { title: 'Anime Teste', episodes: [{ id: ep1, season: 1, number: 1, title: null }] });
  assert.equal(calls.length, 0);

  assert.equal((await send('/api/cast', { body: { url: animeUrl, episode: 'https://evil.com/episodio/x/' }, cookie })).status, 400);
  assert.equal((await send('/api/cast', { body: { url: 'https://animesonlinecc.to/' }, cookie })).status, 400);

  assert.equal((await send('/api/cast', { body: { url: animeUrl, episode: ep1 }, cookie })).status, 200);
  assert.deepEqual(calls.at(-1), ['cast', animeUrl, gv(22), { delivery: 'DELIVERY_SERVE' }]);

  assert.equal((await send('/api/cast', { body: { url: ep1 }, cookie })).status, 200);
  assert.deepEqual(calls.at(-1), ['cast', ep1, gv(22), { delivery: 'DELIVERY_SERVE' }]);
});

test('Castor: delivery forçado vai nas preferences', async () => {
  const k = new Castor('');
  let sent;
  k.findTv = async () => ({ id: 'tv1' });
  k.call = async (m, msg) => { sent = msg; return { castId: 'c1' }; };
  k.watch = async () => {};
  await k.start('https://animesonlinecc.to/anime/x', 'https://gv.example/v.mp4', { delivery: 'DELIVERY_SERVE' });
  assert.equal(sent.preferences.delivery, 'DELIVERY_SERVE');
  assert.deepEqual(sent.source, { stream: { url: 'https://gv.example/v.mp4' } });
});

test('Infinite Fansub: detecção de projeto', () => {
  assert.deepEqual(ifProject('https://infinitefansub.com/projeto/seirei-tsukai-no-blade-dance/pagina/1'), { slug: 'seirei-tsukai-no-blade-dance', page: 1 });
  assert.deepEqual(ifProject('https://infinitefansub.com/projeto/x'), { slug: 'x', page: 1 });
  assert.equal(ifProject('https://infinitefansub.com/projeto/x/pagina/3').page, 3);
  for (const bad of ['https://infinitefansub.com/', 'https://infinitefansub.com/postagens/pagina/2', 'https://evil.com/projeto/x'])
    assert.equal(ifProject(bad), null);
});

test('Infinite Fansub: lista e envio do link direto', async (t) => {
  calls.length = 0;
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const proj = 'https://infinitefansub.com/projeto/anime-teste/pagina/1';
  const od1 = 'https://od.lk/d/AAA/ep1.mkv';
  const od2 = 'https://od.lk/d/BBB/ep2.mkv';
  const html = `<meta property=og:title content="Anime Teste"><div class=episode-list>
<span id=epi1></span><div class=episode-container><header class=episode-header><span >Episódio 1</span></header><div class=episode-links><a href="${od1}">LinkDireto</a></div></div>
<span id=epi2></span><div class=episode-container><header class=episode-header><span >Episódio 2</span></header><div class=episode-links><a href="${od2}">LinkDireto</a></div></div></div>`;
  global.fetch = async (url) => {
    const u = new URL(url);
    const body = u.hostname === 'infinitefansub.com' && u.pathname.startsWith('/projeto/') ? html : null;
    return { ok: !!body, status: body ? 200 : 404, text: async () => body ?? '' };
  };
  const cookie = `midiatv=${auth.cookie()}`;

  const r = await send('/api/cast', { body: { url: proj }, cookie });
  assert.equal(r.status, 200);
  assert.deepEqual(JSON.parse(r.body).choose, { title: 'Anime Teste', episodes: [
    { id: od1, season: 1, number: 1, title: null },
    { id: od2, season: 1, number: 2, title: null },
  ] });
  assert.equal(calls.length, 0);

  assert.equal((await send('/api/cast', { body: { url: proj, episode: 'https://evil.com/x.mkv' }, cookie })).status, 400);
  assert.equal((await send('/api/cast', { body: { url: 'https://infinitefansub.com/' }, cookie })).status, 400);

  assert.equal((await send('/api/cast', { body: { url: proj, episode: od1 }, cookie })).status, 200);
  assert.deepEqual(calls.at(-1), ['cast', proj, od1]);
});
