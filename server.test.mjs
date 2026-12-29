// Rodar: node --test
import assert from 'node:assert/strict';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, readdirSync, rmSync, statSync, writeFileSync } from 'node:fs';
import http from 'node:http';
import { tmpdir } from 'node:os';
import path from 'node:path';
import { after, before, test } from 'node:test';
import { Auth, applyUpdate, Castor, Enhancer, History, LocalEnhancer, Queue, parseGpu, canStart, jpegs, livePlaylist, queueItem, animefireAnimeId, cacheKeyFor, createApp, ifProject, parseEpisodes, parseLink, sourceFor, wpSite, SiteStore, isDirectVideo, parseDirectLinks, probeSite, resolveLink, topanimesKind, topanimesParseEpisodes, topanimesPlayerFrames, protectorAccess, topanimesPlayerVideos, topanimesLang, isEpisodeLikeUrl, parseDooPlayEpisodes, iframeSrcs, mediaUrlsFromJson, mediaUrlsFromHtml, embedStream, embedStreamFromPage, meusPlayerVideo, playerSourcesFromHtml, playerSourcesFromJson, playerCaptionsFromJson, qualityRank, detectLangs, animesdigitalKind, animesdigitalParseEpisodes, dailymotionIds, dailymotionConfigUrls, srtToVtt, animeLinkFor, canonicalizeLink } from './server.mjs';

const dir = mkdtempSync(path.join(tmpdir(), 'senpaicast-'));
const file = path.join(dir, 'senha.json');
const calls = [];
const castor = {
  device: { name: 'TV' }, cast: null, refreshTv() {},
  async start(...a) { calls.push(['cast', ...a]); },
  async control(a, p) { calls.push([a, p]); },
};
const auth = new Auth(file);
const app = createApp({ castor, auth, page: () => '<html>', sites: new SiteStore(path.join(dir, 'sites-app.json')) });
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
  assert.equal((await send('/api/stop', { body: {}, cookie: `senpaicast=${'0'.repeat(64)}` })).status, 401);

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

test('senha: arquivo cortado não impede de abrir e o que está certo não é regravado', () => {
  const dir = mkdtempSync(path.join(tmpdir(), 'senpaicast-senha-')), f = path.join(dir, 'senha.json');
  const a = new Auth(f); a.create('1234');
  const text = readFileSync(f, 'utf8'), at = statSync(f).mtimeMs;
  assert.equal(new Auth(f).cookie(), a.cookie());
  assert.equal(statSync(f).mtimeMs, at);
  writeFileSync(f, text.slice(0, 40));
  assert.equal(new Auth(f).configured, false);
  assert.deepEqual(readdirSync(dir), ['senha.json']); // sem sobra do arquivo temporário
  rmSync(dir, { recursive: true, force: true });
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

const frame = (o, flag = 0) => { const b = Buffer.from(JSON.stringify(o)); const h = Buffer.alloc(5); h[0] = flag; h.writeUInt32BE(b.length, 1); return Buffer.concat([h, b]); };
const watchReply = (...events) => ({ body: (async function* () { for (const e of events) yield typeof e === 'number' ? (await pause(e), Buffer.alloc(0)) : frame(e); })() });
const playhead = (position, duration, paused) => ({ status: { casting: { playhead: { position: `${position}s`, duration: `${duration}s`, ...(paused ? { paused } : {}) } } } });

test('Castor: o pedido do Watch vai no envelope do Connect', async () => {
  let got;
  const srv = http.createServer(async (req, res) => { const b = []; for await (const c of req) b.push(c); got = [req.headers['content-type'], Buffer.concat(b)]; res.end(frame({ ended: { completed: {} } })); });
  await new Promise((r) => srv.listen(0, '127.0.0.1', r));
  const c = { id: 'c1', phase: 'connecting' };
  await new Castor(`http://127.0.0.1:${srv.address().port}`).watch(c);
  srv.close();
  assert.deepEqual(got, ['application/connect+json', frame({ castId: 'c1' })]);
  assert.equal(c.phase, 'ended');
});

test('Castor: a posição e a pausa vêm da TV, e o relógio só anda entre um relato e outro', () => {
  const k = new Castor('');
  const c = k.cast = { id: 'x', phase: 'connecting', duration: 1000, paused: false, offset: 0, posBase: 0, tickAt: Date.now() - 9000, enhanceId: 'e' };
  k.tickEnhance();
  assert.equal(c.posBase, 0); // a TV ainda abrindo não conta tempo
  applyUpdate(c, playhead(500, 1000));
  c.tickAt -= 3000; k.tickEnhance();
  assert.ok(c.position >= 503 && c.position < 504);
  applyUpdate(c, playhead(501, 1000, true)); // pausaram no controle da TV
  c.tickAt -= 3000; k.tickEnhance();
  assert.deepEqual([c.position, c.paused], [501, true]);
  applyUpdate(c, playhead(501, 1000));
  assert.equal(c.paused, false);
});

test('Castor: a conexão que cai é refeita; sem resposta, o vídeo falha com aviso', async () => {
  const k = new Castor('');
  const replies = [watchReply(playhead(5, 10)), watchReply({ ended: { completed: {} } })];
  k.request = async () => { if (!replies.length) throw new Error('caiu'); return replies.shift(); };
  const c = { id: 'x', phase: 'connecting' };
  await k.watch(c);
  assert.equal(c.phase, 'ended');
  const d = { id: 'y', phase: 'casting' };
  await k.watch(d);
  assert.deepEqual([d.phase, d.error], ['failed', 'O Castor parou de responder.']);
});

test('fluxo do Castor com mensagens partidas', async () => {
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
    if (m === 'CastService/Watch') return watchReply({ ended: { completed: {} } });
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
  const cookie = `senpaicast=${auth.cookie()}`;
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

test('AnimeFire: escolha de áudio dublado/legendado com fallback', async (t) => {
  calls.length = 0;
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const api = {
    '/anime/dubleg': { data: { hero: { titles: { BR: 'Anime Dub/Leg' } }, episodes: [
      { id: 'epBoth', season: 1, number: 1, title: 'Dois áudios', audio: 'Dublado & Legendado' },
      { id: 'epLeg', season: 1, number: 2, title: 'Só legenda', audio: 'Legendado' },
    ] } },
    '/episode/epBoth': { data: { streams: [
      { audio: 'dublado', is_offline: false, url: 'https://cdn.example/dub/h.jpg' },
      { audio: 'legendado', is_offline: false, url: 'https://cdn.example/leg/h.jpg' },
    ] } },
    '/episode/epLeg': { data: { streams: [
      { audio: 'legendado', is_offline: false, url: 'https://cdn.example/legonly/h.jpg' },
    ] } },
  };
  global.fetch = async (url) => {
    const body = api[new URL(url).pathname];
    return { ok: !!body, status: body ? 200 : 404, json: async () => body ?? {} };
  };
  const cookie = `senpaicast=${auth.cookie()}`;
  const link = 'https://animefire.one/anime/dubleg';
  const cast = (episode, audio) => send('/api/cast', { body: { url: link, episode, ...(audio ? { audio } : {}) }, cookie });

  assert.equal((await cast('epBoth', 'legendado')).status, 200);
  assert.deepEqual(calls.pop(), ['cast', link, 'https://cdn.example/leg/h.jpg']);
  assert.equal(JSON.parse((await send('/api/state', { cookie })).body).history[0].audio, 'legendado');

  assert.equal((await cast('epBoth', 'dublado')).status, 200);
  assert.deepEqual(calls.pop(), ['cast', link, 'https://cdn.example/dub/h.jpg']);

  // Sem preferência: mantém o comportamento antigo (primeiro stream disponível).
  assert.equal((await cast('epBoth')).status, 200);
  assert.deepEqual(calls.pop(), ['cast', link, 'https://cdn.example/dub/h.jpg']);

  // Episódio só legendado: pedir dublado cai no legendado em vez de falhar.
  assert.equal((await cast('epLeg', 'dublado')).status, 200);
  assert.deepEqual(calls.pop(), ['cast', link, 'https://cdn.example/legonly/h.jpg']);
});

test('LocalEnhancer: navega pastas, filtra vídeos e lista unidades', () => {
  const root = mkdtempSync(path.join(tmpdir(), 'senpaicast-local-'));
  mkdirSync(path.join(root, 'Sub'));
  mkdirSync(path.join(root, '$Recycle.Bin')); // pasta de sistema: some da navegação
  writeFileSync(path.join(root, 'ep1.mkv'), 'x');
  writeFileSync(path.join(root, 'ep2.mp4'), 'x');
  writeFileSync(path.join(root, 'nota.txt'), 'x');
  const local = new LocalEnhancer({ enhancer: { ffmpeg: 'ffmpeg' } });
  const l = local.list(root);
  assert.equal(l.path, path.resolve(root));
  assert.deepEqual(l.dirs.map((d) => d.name), ['Sub']);
  assert.deepEqual(l.files.map((f) => f.name), ['ep1.mkv', 'ep2.mp4']);
  assert.equal(l.files[0].path, path.join(path.resolve(root), 'ep1.mkv'));
  assert.equal(l.parent, path.dirname(path.resolve(root)));
  assert.ok(Array.isArray(l.shortcuts));
  const roots = local.list(null);
  assert.equal(roots.path, null);
  assert.ok(Array.isArray(roots.drives));
  assert.ok(Array.isArray(roots.shortcuts));
  assert.throws(() => local.list(path.join(root, 'nao-existe')), /Pasta não encontrada/);
  rmSync(root, { recursive: true, force: true });
});

test('Anime4K: upscale local multipasse até o alvo (sem o teto de 1080p da TV)', () => {
  const enh = new Enhancer({ port: 8090 });
  assert.equal(enh.localUpscale(480, false, 2160).passes, 3);
  assert.equal(enh.localUpscale(720, false, 2160).passes, 2);
  assert.equal(enh.localUpscale(1080, false, 2160).passes, 1);
  assert.equal(enh.localUpscale(480, false, 1080).passes, 2);
  const r = enh.localUpscale(480, false, 2160);
  assert.match(r.mode, /480p → 2160p/);
  assert.equal(r.vf.split('libplacebo').length - 1, 3);
  assert.match(r.vf, /min\(ih\*2,2160\)/);
  assert.ok(r.shaders['p1.glsl'] && r.shaders['up.glsl']);
});

test('arquivo do PC no lugar do link: TV sem melhoria, melhorado e no player', async (t) => {
  const root = mkdtempSync(path.join(tmpdir(), 'senpaicast-pc-')), mine = path.join(root, 'Meu anime #1.mkv');
  writeFileSync(mine, '0123456789'); writeFileSync(path.join(root, 'senha.json'), '{}');
  const calls = [], prepared = [], hist = new History();
  const castor = { device: { name: 'TV' }, cast: null, async start(...a) { calls.push(a); }, async control() {} };
  const enh = new Enhancer({ port: 8090 }), id = 'cd'.repeat(8);
  let subtitle = null;
  enh.probe = async () => ({ subtitle });
  enh.prepare = async (url, opts) => { prepared.push([url, opts.quality, opts.engine]); enh.sessions.set(id, { id, dir: root, phase: 'ready', cached: true });
    return { id, done: Promise.resolve({ id, url: `http://127.0.0.1:8090/hls/${id}/index.m3u8`, duration: 10, mode: '720p → 1080p' }) }; };
  const app = createApp({ castor, auth, page: () => '', enhancer: enh, history: hist });
  await new Promise((r) => app.listen(0, '127.0.0.1', r));
  t.after(() => { app.close(); rmSync(root, { recursive: true, force: true }); });
  const base = `http://127.0.0.1:${app.address().port}`, headers = { 'Content-Type': 'application/json', Cookie: `senpaicast=${auth.cookie()}` };
  const go = (p, body) => fetch(`${base}/api/${p}`, { method: 'POST', headers, body: JSON.stringify(body) });

  assert.equal((await go('cast', { url: mine, title: 'Meu anime #1' })).status, 200);
  const [link, url, opts] = calls[0];
  assert.equal(link, mine);
  assert.match(url, /^http:\/\/127\.0\.0\.1:\d+\/file\/[a-f0-9]{16}\/video\.mkv$/);
  assert.equal(opts.delivery, 'DELIVERY_SERVE');
  assert.equal(await (await fetch(url)).text(), '0123456789');
  for (const [range, status, text] of [['bytes=2-4', 206, '234'], ['bytes=7-', 206, '789'], ['bytes=-2', 206, '89'], ['bytes=50-', 416, '']]) {
    const r = await fetch(url, { headers: { Range: range } });
    assert.deepEqual([r.status, await r.text()], [status, text]);
  }
  assert.equal((await fetch(`${base}/file/${'0'.repeat(16)}/video.mkv`)).status, 404);
  assert.equal(hist.items[0].link, mine);
  assert.equal(hist.lastLink, null); // o campo do link fica para os sites

  assert.equal((await go('cast', { url: mine, enhance: true, quality: 2160 })).status, 200);
  assert.deepEqual(prepared[0], [mine, 1080, 'anime4k']); // na TV, no máximo 1080p
  assert.equal(calls[1][1], `http://127.0.0.1:8090/hls/${id}/index.m3u8`);
  assert.ok((await (await go('watch', { url: mine, quality: 2160 })).json()).file);
  assert.deepEqual(prepared[1], [mine, 2160, 'anime4k']);
  subtitle = 2; // legenda embutida sem melhoria: gravada na imagem, sem filtro
  assert.equal((await go('cast', { url: mine, quality: 2160 })).status, 200);
  assert.deepEqual(prepared[2], [mine, 1080, 'none']);
  assert.equal(hist.items[0].enhance, false);
  for (const bad of ['senha.json', 'sumiu.mkv']) assert.equal((await go('cast', { url: path.join(root, bad) })).status, 400);
});

test('LocalEnhancer: valida arquivo, destino, fila e cancelamento', () => {
  const root = mkdtempSync(path.join(tmpdir(), 'senpaicast-local-'));
  const vid = path.join(root, 'ep1.mkv');
  writeFileSync(vid, 'x');
  const local = new LocalEnhancer({ enhancer: { ffmpeg: 'ffmpeg' } });
  assert.throws(() => local.add(path.join(root, 'nota.txt'), false), /vídeo/);
  assert.throws(() => local.add(path.join(root, 'sumiu.mkv'), false), /não encontrado/);
  local.running = {}; // segura o pump pra não transcodificar no teste
  const id = local.add(vid, true);
  assert.equal(local.jobs[0].phase, 'queued');
  assert.equal(local.jobs[0].targetH, 1080); // qualidade padrão
  assert.equal(local.jobs[0].outPath, path.join(root, 'melhorados', 'ep1.mp4'));
  const id4k = local.add(vid, false, 2160);
  assert.equal(local.jobs.find((j) => j.id === id4k).targetH, 2160);
  const idBad = local.add(vid, false, 999);
  assert.equal(local.jobs.find((j) => j.id === idBad).targetH, 1080); // inválida → padrão
  writeFileSync(path.join(root, 'ep1.mp4'), 'x'); // mesmo nome, outro formato: uma cópia não pode apagar a outra
  const outs = ['ep1.mkv', 'ep1.mp4'].map((f) => { const i = local.add(path.join(root, f), false); return path.basename(local.jobs.find((j) => j.id === i).outPath); });
  assert.deepEqual(outs, ['ep1.mkv.mp4', 'ep1.mp4.mp4']);
  local.jobs = local.jobs.filter((j) => j.id === id);
  assert.deepEqual(local.status().map((j) => j.phase), ['queued']);
  assert.equal(local.cancel(id), true);
  assert.equal(local.jobs.length, 0);
  assert.equal(local.cancel('zzz'), false);
  local.jobs = [{ phase: 'ready' }, { phase: 'queued' }, { phase: 'failed' }];
  local.clearDone();
  assert.deepEqual(local.jobs.map((j) => j.phase), ['queued']);
  rmSync(root, { recursive: true, force: true });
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
  const cookie = `senpaicast=${auth.cookie()}`;

  const r = await send('/api/cast', { body: { url: animeUrl }, cookie });
  assert.equal(r.status, 200);
  assert.deepEqual(JSON.parse(r.body).choose, { title: 'Anime Teste', episodes: [{ id: ep1, season: 1, number: 1, title: null }] });
  assert.equal(calls.length, 0);

  assert.equal((await send('/api/cast', { body: { url: animeUrl, episode: 'https://evil.com/episodio/x/' }, cookie })).status, 400);
  assert.equal((await send('/api/cast', { body: { url: 'https://animesonlinecc.to/' }, cookie })).status, 400);

  assert.equal((await send('/api/cast', { body: { url: animeUrl, episode: ep1 }, cookie })).status, 200);
  assert.deepEqual(calls.at(-1), ['cast', animeUrl, gv(22), { delivery: 'DELIVERY_SERVE' }]);

  assert.equal((await send('/api/cast', { body: { url: ep1 }, cookie })).status, 200);
  // O episódio colado direto vira o anime + episódio: o link guardado é a página da série.
  assert.deepEqual(calls.at(-1), ['cast', animeUrl, gv(22), { delivery: 'DELIVERY_SERVE' }]);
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
  const cookie = `senpaicast=${auth.cookie()}`;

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

test('Anime4K: duração conhecida não é apagada por playhead sem duração', () => {
  const c = { phase: 'casting', duration: 1440, enhanceId: 'x' };
  applyUpdate(c, { status: { casting: { playhead: { position: '10s', duration: null } } } });
  assert.equal(c.duration, 1440);
  assert.equal(c.position, 10);
});

test('Anime4K: mostra a placa que roda os filtros, ou o processador', () => {
  const line = (d) => `[Vulkan @ 0] GPU listing:\n[Vulkan @ 0]     0: ${d}\n[Vulkan @ 0] Device 0 selected: ${d}\n`;
  assert.equal(parseGpu(line('NVIDIA GeForce RTX 2060 SUPER (discrete) (0x1f06)')), 'NVIDIA GeForce RTX 2060 SUPER');
  assert.equal(parseGpu(line('Intel(R) UHD Graphics 770 (integrated) (0x4680)')), 'Intel(R) UHD Graphics 770');
  assert.equal(parseGpu(line('llvmpipe (LLVM 19.1.7, 256 bits) (software) (0x0)')), null);
  assert.equal(parseGpu(''), 'modelo não identificado');
});

test('Anime4K: grava com NVIDIA, AMD ou processador, nessa ordem, testando uma vez só', async () => {
  const pick = async (works) => {
    const enh = new Enhancer({ port: 8090 }), tried = [];
    enh.canEncode = async (e) => { tried.push(e[1]); return works.includes(e[1]); };
    enh.gpuName = async () => 'RTX';
    await enh.encoder();
    assert.deepEqual(enh.hardware, { gpu: 'RTX', encoder: tried.find((e) => works.includes(e)) ?? 'libx264' });
    return [(await enh.encoder())[1], tried];
  };
  assert.deepEqual(await pick(['h264_nvenc', 'h264_amf']), ['h264_nvenc', ['h264_nvenc']]);
  assert.deepEqual(await pick(['h264_amf']), ['h264_amf', ['h264_nvenc', 'h264_amf']]);
  assert.deepEqual(await pick([]), ['libx264', ['h264_nvenc', 'h264_amf']]);
});

test('Anime4K: Enhancer.file valida nome e sessão', () => {
  const enh = new Enhancer({ port: 8090 });
  const dir = mkdtempSync(path.join(tmpdir(), 'senpaicast-a4k-file-'));
  try {
    writeFileSync(path.join(dir, 'index.m3u8'), '#EXTM3U');
    const id = 'ab'.repeat(8);
    enh.sessions.set(id, { id, dir });
    assert.ok(enh.file(id, 'index.m3u8'));
    assert.equal(enh.file(id, 'video.mp4'), null);
    assert.equal(enh.file(id, '../senha.json'), null);
    assert.equal(enh.file('cd'.repeat(8), 'index.m3u8'), null);
  } finally { rmSync(dir, { recursive: true, force: true }); }
});

test('Anime4K: tickEnhance acompanha posição, pausa e seek', () => {
  const k = new Castor('');
  k.cast = { enhanceId: 'x', phase: 'casting', duration: 100, paused: false, offset: 0, posBase: 0, tickAt: Date.now() - 5000 };
  k.tickEnhance();
  assert.ok(k.cast.position >= 4.9 && k.cast.position <= 5.5);
  k.cast.paused = true; const p = k.cast.position;
  k.cast.tickAt = Date.now() - 3000; k.tickEnhance();
  assert.equal(k.cast.position, p);
  k.cast.offset = 60; k.cast.posBase = 0; k.cast.tickAt = Date.now(); k.tickEnhance();
  assert.ok(k.cast.position >= 60 && k.cast.position < 61);
  k.cast.offset = 200; k.cast.posBase = 0; k.cast.tickAt = Date.now(); k.tickEnhance();
  assert.equal(k.cast.phase, 'ended');
});

test('Anime4K: modo automático pela resolução da fonte', () => {
  const enh = new Enhancer({ port: 8090 });
  assert.equal(enh.chainFor(1080).mode, '1080p');
  assert.equal(enh.chainFor(2160).mode, '2160p');
  assert.equal(enh.chainFor(720).mode, '720p');
  assert.equal(enh.chainFor(480).mode, '480p');
  assert.equal(enh.chainFor(360).mode, '360p');
  assert.equal(enh.chainFor(null).mode, '720p');
  assert.ok(enh.chainFor(480).shader.includes('Denoise'));
  assert.ok(enh.chainFor(1080).shader.includes('Restore'));
  assert.equal(enh.chainFor(1080, true).mode, '1080p · rápido');
  assert.equal(enh.chainFor(480, true).mode, '480p · rápido');
  assert.ok(!enh.chainFor(1080, true).shader.includes('Restore'));
});

test('Anime4K: bestVariant escolhe a maior resolução do master HLS', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const enh = new Enhancer({ port: 8090 });
  const base = 'https://cdn.example/i/tok/h.jpg';
  const master = '#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1000,RESOLUTION=636x360\nlow/p.jpg\n#EXT-X-STREAM-INF:BANDWIDTH=2000,RESOLUTION=848x480\nhigh/p.jpg\n';
  global.fetch = async () => ({ ok: true, text: async () => master });
  assert.equal(await enh.bestVariant(base, 'https://animefire.one/'), 'https://cdn.example/i/tok/high/p.jpg');
  global.fetch = async () => ({ ok: true, text: async () => '#EXTM3U\n#EXTINF:4,\nseg0.ts\n' });
  assert.equal(await enh.bestVariant(base), base);
});

test('Anime4K: cast com melhoria, rota MP4 com range e limpeza no stop', async (t) => {
  const dir = mkdtempSync(path.join(tmpdir(), 'senpaicast-a4k-app-'));
  const calls = [];
  const castor = { device: { name: 'TV' }, cast: null,
    async start(...a) { calls.push(['cast', ...a]); },
    async control(a, p) { calls.push([a, p]); } };
  const enh = new Enhancer({ port: 8090 });
  const starts = [], stops = [];
  const id = 'ab'.repeat(8);
  enh.prepare = async (url, { cancelled, queued, progress, ...opts }) => { starts.push([url, opts]); enh.sessions.set(id, { id, dir }); enh.current = id;
    return { id, done: Promise.resolve({ id, url: `http://127.0.0.1:8090/hls/${id}/index.m3u8`, duration: 1440, mode: '480p' }) }; };
  const realStop = enh.stop.bind(enh);
  enh.stop = (x) => { stops.push(x ?? enh.current); realStop(x); };
  const app = createApp({ castor, auth, page: () => '<html>', enhancer: enh });
  let port;
  await new Promise((r) => app.listen(0, '127.0.0.1', () => { port = app.address().port; r(); }));
  t.after(() => { app.close(); rmSync(dir, { recursive: true, force: true }); });
  const cookie = `senpaicast=${auth.cookie()}`;
  const go = (url, body, range) => new Promise((resolve, reject) => {
    const headers = { Host: `127.0.0.1:${port}`, 'Content-Type': 'application/json', Origin: `http://127.0.0.1:${port}`, Cookie: cookie };
    if (range) headers.Range = range;
    const req = http.request({ port, host: '127.0.0.1', path: url, method: body === undefined ? 'GET' : 'POST', headers },
      async (res) => { const chunks = []; for await (const c of res) chunks.push(c);
        resolve({ status: res.statusCode, body: Buffer.concat(chunks), type: res.headers['content-type'], range: res.headers['content-range'] }); });
    req.on('error', reject);
    req.end(body === undefined ? undefined : JSON.stringify(body));
  });

  // Link de arquivo direto com melhoria: HLS local vai pro Castor com SERVE.
  assert.equal((await go('/api/cast', { url: 'https://a.com/v.mp4', enhance: true })).status, 200);
  assert.deepEqual(starts[0], ['https://a.com/v.mp4', { referer: undefined, format: undefined, fast: false, quality: 1080, engine: 'anime4k', cacheKey: cacheKeyFor('https://a.com/v.mp4', undefined, false), subtitle: null }]);
  assert.deepEqual(calls.at(-1), ['cast', 'https://a.com/v.mp4', `http://127.0.0.1:8090/hls/${id}/index.m3u8`,
    { delivery: 'DELIVERY_SERVE', enhanceId: id, enhanceMode: '480p', duration: 1440 }]);

  // Página genérica (sem vídeo direto) não tem como transcodificar.
  assert.equal((await go('/api/cast', { url: 'https://a.com/watch', enhance: true })).status, 400);

  // Rota HLS serve playlist e segmento; sessão desconhecida dá 404.
  writeFileSync(path.join(dir, 'index.m3u8'), '#EXTM3U\n#EXT-X-ENDLIST');
  writeFileSync(path.join(dir, 'seg00000.ts'), 'TS');
  const pl = await go(`/hls/${id}/index.m3u8`);
  assert.equal(pl.status, 200);
  assert.match(pl.type, /mpegurl/);
  assert.equal((await go(`/hls/${id}/seg00000.ts`)).status, 200);
  assert.equal((await go(`/hls/${'cd'.repeat(8)}/index.m3u8`)).status, 404);

  // Stop limpa a sessão de transcode.
  assert.equal((await go('/api/stop', {})).status, 200);
  assert.ok(stops.length >= 1);

  // Pular sem fila dá erro claro.
  assert.equal((await go('/api/queue/next', {})).status, 400);
});

test('fila: toca o 1º, prepara o próximo em background e avança ao terminar', async () => {
  const calls = [];
  const castor = { cast: null, onEnded: null,
    async start(...a) { calls.push(a); this.cast = { enhanceId: a[2].enhanceId, phase: 'casting', duration: a[2].duration }; } };
  let n = 0;
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'id' + (++n); const s = { id, progress: 0, phase: 'transcoding', queued: opts.queued }; this.sessions.set(id, s);
      return { id, session: s, done: Promise.resolve({ id, url: `http://x/hls/${id}/index.m3u8`, duration: 100, mode: 'C' }) }; },
    async start(url, opts) { return (await this.prepare(url, opts)).done; },
    stop(id) { this.sessions.delete(id); } };
  const q = new Queue({ castor, enhancer });
  const wait = () => new Promise((r) => setTimeout(r, 15));

  q.add({ link: 'L1', streamUrl: 'S1', title: 'Ep1', number: 1 });
  await wait();
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], 'L1');

  q.add({ link: 'L2', streamUrl: 'S2', title: 'Ep2', number: 2 });
  await wait();
  assert.equal(calls.length, 1);
  assert.equal(q.items.length, 1);
  assert.ok(q.preparing);
  assert.deepEqual(q.status()[0], { title: 'Ep2', number: 2, preparing: false, ready: true, progress: 100, mode: 'C', error: null });

  await q.advance();
  assert.equal(calls.length, 2);
  assert.equal(calls[1][0], 'L2');
  assert.equal(q.items.length, 0);

  q.add({ link: 'L3', streamUrl: 'S3', title: 'Ep3', number: 3 });
  await wait();
  q.clear();
  assert.equal(q.items.length, 0);
  assert.equal(q.preparing, null);
});

test('fila manual: sem auto-play prepara e espera o Iniciar', async () => {
  const calls = [];
  const castor = { cast: null, onEnded: null,
    async start(...a) { calls.push(a); this.cast = { enhanceId: a[2].enhanceId, phase: 'casting', duration: a[2].duration }; } };
  let n = 0;
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'id' + (++n); const s = { id, progress: 0, phase: 'transcoding', queued: opts.queued }; this.sessions.set(id, s);
      return { id, session: s, done: Promise.resolve({ id, url: `http://x/hls/${id}/index.m3u8`, duration: 100, mode: 'C' }) }; },
    async start(url, opts) { return (await this.prepare(url, opts)).done; },
    stop(id) { this.sessions.delete(id); } };
  const q = new Queue({ castor, enhancer });
  q.autoPlay = false;
  const wait = () => new Promise((r) => setTimeout(r, 15));

  q.add({ link: 'L1', streamUrl: 'S1', title: 'Ep1', number: 1 });
  await wait();
  assert.equal(calls.length, 0);
  assert.ok(q.pending);
  assert.equal(q.pending.info.link, 'L1');

  assert.equal(await q.startPending(), true);
  assert.equal(calls.length, 1);
  assert.equal(calls[0][0], 'L1');
  assert.equal(q.pending, null);

  q.add({ link: 'L2', streamUrl: 'S2', title: 'Ep2', number: 2 });
  await wait();
  assert.equal(calls.length, 1);
  await q.advance();
  assert.equal(calls.length, 1);
  assert.ok(q.pending);
  assert.equal(q.pending.info.link, 'L2');
  assert.equal(await q.startPending(), true);
  assert.equal(calls.length, 2);
  assert.equal(calls[1][0], 'L2');
});

test('fila: pular para o próximo para o atual e toca o próximo na hora', async () => {
  const calls = [];
  const castor = { cast: null, onEnded: null,
    async start(...a) { calls.push(['cast', ...a]); this.cast = { enhanceId: a[2].enhanceId, phase: 'casting', duration: a[2].duration }; },
    async control(a) { calls.push([a]); if (a === 'stop' && this.cast) this.cast.phase = 'ended'; } };
  let n = 0;
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'id' + (++n); const s = { id, progress: 0, phase: 'transcoding', queued: opts.queued }; this.sessions.set(id, s);
      return { id, session: s, done: Promise.resolve({ id, url: `http://x/hls/${id}/index.m3u8`, duration: 100, mode: '480p' }) }; },
    async start(url, opts) { return (await this.prepare(url, opts)).done; },
    stop(id) { this.sessions.delete(id); } };
  const q = new Queue({ castor, enhancer });
  const wait = () => new Promise((r) => setTimeout(r, 15));

  q.add({ link: 'L1', streamUrl: 'S1', title: 'Ep1', number: 1 });
  await wait();
  q.add({ link: 'L2', streamUrl: 'S2', title: 'Ep2', number: 2 });
  await wait();
  assert.equal(q.status()[0].ready, true);

  await q.skip();
  assert.ok(calls.some((c) => c[0] === 'stop'));
  const casts = calls.filter((c) => c[0] === 'cast');
  assert.equal(casts.length, 2);
  assert.equal(casts[1][1], 'L2');
  assert.equal(q.items.length, 0);
  await assert.rejects(() => q.skip(), /próximo episódio/);
});

test('fila: pular com próximo ainda preparando espera e mostra o progresso', async () => {
  const calls = [];
  const castor = { cast: null, onEnded: null,
    async start(...a) { calls.push(a); this.cast = { enhanceId: a[2].enhanceId, phase: 'casting', duration: a[2].duration }; },
    async control(a) { if (a === 'stop' && this.cast) this.cast.phase = 'ended'; } };
  let n = 0, gate = null;
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'id' + (++n); const s = { id, progress: 0, phase: 'transcoding', queued: opts.queued }; this.sessions.set(id, s);
      const done = n === 1
        ? Promise.resolve({ id, url: `http://x/hls/${id}/index.m3u8`, duration: 100, mode: '480p' })
        : new Promise((r) => { gate = () => r({ id, url: `http://x/hls/${id}/index.m3u8`, duration: 100, mode: '480p' }); });
      return { id, session: s, done }; },
    async start(url, opts) { return (await this.prepare(url, opts)).done; },
    stop(id) { this.sessions.delete(id); } };
  const q = new Queue({ castor, enhancer });
  const wait = () => new Promise((r) => setTimeout(r, 15));

  q.add({ link: 'L1', streamUrl: 'S1' });
  await wait();
  q.add({ link: 'L2', streamUrl: 'S2' });
  await wait();
  assert.equal(calls.length, 1);

  const skipping = q.skip();
  await wait();
  // O preparo do próximo virou principal (barra de progresso) e a TV ainda não trocou.
  assert.equal(enhancer.sessions.get('id2').queued, false);
  assert.equal(calls.length, 1);
  gate();
  await skipping;
  assert.equal(calls.length, 2);
  assert.equal(calls[1][0], 'L2');
});

test('cache: chave estável, hit reaproveita sem transcode, stop preserva e limpar libera', async () => {
  assert.equal(cacheKeyFor('https://x/anime/a', 'ep1', false), cacheKeyFor('https://x/anime/a', 'ep1', false));
  assert.notEqual(cacheKeyFor('https://x/anime/a', 'ep1', false), cacheKeyFor('https://x/anime/a', 'ep1', true));
  assert.notEqual(cacheKeyFor('https://x/anime/a', 'ep1', false), cacheKeyFor('https://x/anime/a', 'ep2', false));
  // Dublado (padrão) mantém a chave legada; legendado não reaproveita o cache do dublado.
  assert.equal(cacheKeyFor('https://x/anime/a', 'ep1', false), cacheKeyFor('https://x/anime/a', 'ep1', false, 'dublado'));
  assert.notEqual(cacheKeyFor('https://x/anime/a', 'ep1', false, 'dublado'), cacheKeyFor('https://x/anime/a', 'ep1', false, 'legendado'));

  const cacheDir = mkdtempSync(path.join(tmpdir(), 'senpaicast-cache-'));
  const enh = new Enhancer({ port: 8090, cacheDir });
  try {
    const key = cacheKeyFor('https://x/v.mkv', undefined, false);
    const entry = path.join(cacheDir, key);
    mkdirSync(entry, { recursive: true });
    writeFileSync(path.join(entry, 'meta.json'), JSON.stringify({ duration: 123, mode: 'C' }));
    writeFileSync(path.join(entry, 'index.m3u8'), '#EXTM3U\n#EXT-X-ENDLIST\n');

    const { session, done } = await enh.prepare('https://x/v.mkv', { cacheKey: key });
    assert.equal(session.cached, true);
    assert.equal(session.phase, 'ready');
    assert.equal(session.proc, null);
    const r = await done;
    assert.equal(r.duration, 123);
    assert.equal(r.mode, '480p → 1080p');
    assert.equal(enh.cacheInfo().count, 1);

    enh.stop(session.id);
    assert.ok(existsSync(entry));
    assert.equal(enh.clearCache(), 1);
    assert.equal(enh.cacheInfo().count, 0);

    // Meta novo guarda a altura da fonte; o modo rápido entra no rótulo.
    const key2 = cacheKeyFor('https://x/v.mkv', undefined, true);
    const entry2 = path.join(cacheDir, key2);
    mkdirSync(entry2, { recursive: true });
    writeFileSync(path.join(entry2, 'meta.json'), JSON.stringify({ duration: 123, height: 720 }));
    writeFileSync(path.join(entry2, 'index.m3u8'), '#EXTM3U\n#EXT-X-ENDLIST\n');
    const hit2 = await enh.prepare('https://x/v.mkv', { cacheKey: key2, fast: true });
    assert.equal((await hit2.done).mode, '720p → 1080p · rápido');
    enh.stop(hit2.session.id);
    assert.equal(enh.clearCache(), 1);
  } finally { rmSync(cacheDir, { recursive: true, force: true }); }
});

test('seek: alvo segura posição velha da TV e falha do comando desfaz', async () => {
  const k = new Castor('');
  k.call = async () => ({});
  k.cast = { id: 'c1', phase: 'casting', position: 100, duration: 1000, seekTarget: null, seekAt: 0 };
  await k.control('seek', 130);
  assert.equal(k.cast.position, 130);
  assert.equal(k.cast.seekTarget, 130);
  applyUpdate(k.cast, { status: { casting: { playhead: { position: '101s' } } } });
  assert.equal(k.cast.position, 130);
  applyUpdate(k.cast, { status: { casting: { playhead: { position: '131s' } } } });
  assert.equal(k.cast.position, 131);
  assert.equal(k.cast.seekTarget, null);
  k.call = async () => { throw new Error('x'); };
  await assert.rejects(() => k.control('seek', 500));
  assert.equal(k.cast.position, 131);
  assert.equal(k.cast.seekTarget, null);
});

test('seek relativo via API: cliques seguidos somam do alvo e clampam', async () => {
  const k = new Castor('');
  const sent = [];
  k.call = async (m, msg) => { sent.push(msg.position); return {}; };
  k.cast = { id: 'c1', phase: 'casting', position: 100, duration: 1000, seekTarget: null, seekAt: 0 };
  const app = createApp({ castor: k, auth, page: () => '<html>' });
  let p;
  await new Promise((r) => app.listen(0, '127.0.0.1', () => { p = app.address().port; r(); }));
  const cookie = `senpaicast=${auth.cookie()}`;
  const go = (body) => new Promise((resolve, reject) => {
    const req = http.request({ port: p, host: '127.0.0.1', path: '/api/seek', method: 'POST',
      headers: { Host: `127.0.0.1:${p}`, 'Content-Type': 'application/json', Origin: `http://127.0.0.1:${p}`, Cookie: cookie } },
      async (res) => { let raw = ''; for await (const c of res) raw += c; resolve({ status: res.statusCode, body: raw }); });
    req.on('error', reject);
    req.end(JSON.stringify(body));
  });
  try {
    assert.equal((await go({ by: 30 })).status, 200);
    assert.equal((await go({ by: 30 })).status, 200);
    assert.deepEqual(sent, ['130s', '160s']);
    assert.equal((await go({ by: -5000 })).status, 200);
    assert.equal(sent.at(-1), '0s');
    assert.equal((await go({ position: 2000 })).status, 200);
    assert.equal(sent.at(-1), '1000s');
    k.cast.position = null; k.cast.seekTarget = null;
    assert.equal((await go({ by: 30 })).status, 400);
  } finally { app.close(); }
});

test('histórico: deduplica, persiste e limpa; último link fica salvo', () => {
  const hfile = path.join(dir, 'history.json');
  const h = new History(hfile);
  h.record({ link: 'https://a.com/x', episode: 'ep1', title: 'Ep 1', number: 1, enhance: true, fast: false });
  h.record({ link: 'https://a.com/x', episode: 'ep2', title: 'Ep 2', number: 2 });
  h.record({ link: 'https://a.com/x', episode: 'ep1', title: 'Ep 1', number: 1, enhance: true, mode: '720p → 1080p' });
  assert.equal(h.items.length, 2);
  assert.equal(h.items[0].episode, 'ep1');
  assert.equal(h.lastLink, 'https://a.com/x');
  const h2 = new History(hfile);
  assert.equal(h2.items.length, 2);
  assert.equal(h2.items[0].title, 'Ep 1');
  assert.equal(h2.items[0].mode, '720p → 1080p'); // original e saída ficam no histórico
  h2.clear();
  assert.equal(new History(hfile).items.length, 0);
  assert.equal(new History(hfile).lastLink, 'https://a.com/x');
});

test('histórico na API: cast grava, state expõe e limpar esvazia', async () => {
  const hist = new History(path.join(dir, 'hist-api.json'));
  const castor2 = { device: { name: 'TV' }, cast: null, async start() {}, async control() {} };
  const app = createApp({ castor: castor2, auth, page: () => '<html>', history: hist });
  let p;
  await new Promise((r) => app.listen(0, '127.0.0.1', () => { p = app.address().port; r(); }));
  const cookie = `senpaicast=${auth.cookie()}`;
  const go = (url, body) => new Promise((resolve, reject) => {
    const req = http.request({ port: p, host: '127.0.0.1', path: url, method: body === undefined ? 'GET' : 'POST',
      headers: { Host: `127.0.0.1:${p}`, 'Content-Type': 'application/json', Origin: `http://127.0.0.1:${p}`, Cookie: cookie } },
      async (res) => { let raw = ''; for await (const c of res) raw += c; resolve({ status: res.statusCode, body: raw }); });
    req.on('error', reject);
    req.end(body === undefined ? undefined : JSON.stringify(body));
  });
  try {
    assert.equal((await go('/api/cast', { url: 'https://a.com/v.mp4', title: 'Filme', number: 3 })).status, 200);
    const st = JSON.parse((await go('/api/state')).body);
    assert.equal(st.history.length, 1);
    assert.deepEqual([st.history[0].link, st.history[0].title, st.history[0].number, st.history[0].enhance], ['https://a.com/v.mp4', 'Filme', 3, false]);
    assert.equal(st.lastLink, 'https://a.com/v.mp4');
    assert.equal((await go('/api/history/clear', {})).status, 200);
    assert.equal(JSON.parse((await go('/api/state')).body).history.length, 0);
  } finally { app.close(); }
});

test('fila: onCast avisa o histórico só quando o episódio entra na TV', async () => {
  const castor = { cast: null, onEnded: null, async start(...a) { this.cast = { enhanceId: a[2].enhanceId, phase: 'casting' }; } };
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'h' + url; const s = { id, progress: 100, phase: 'ready', queued: opts.queued }; this.sessions.set(id, s);
      return { id, session: s, done: Promise.resolve({ id, url: 'http://x/' + id, duration: 100, mode: '480p' }) }; },
    async start(url, opts) { return (await this.prepare(url, opts)).done; },
    stop(id) { this.sessions.delete(id); } };
  const q = new Queue({ castor, enhancer });
  const seen = [];
  q.onCast = (info) => seen.push(info.link);
  q.autoPlay = false;
  q.add({ link: 'L1', streamUrl: 'S1' });
  await new Promise((r) => setTimeout(r, 15));
  assert.deepEqual(seen, []);
  await q.startPending();
  assert.deepEqual(seen, ['L1']);
});

// TV e melhoria falsas: ms(url) é quanto o preparo demora e fail(url) diz se ele falha.
function fakes({ ms = () => 5, fail = () => false } = {}) {
  const castor = new Castor('');
  const played = [], stopped = [], prepared = [];
  castor.call = async () => ({});
  castor.start = async (link, url, o = {}) => { played.push(link);
    castor.cast = { id: link, phase: 'casting', enhanceId: o.enhanceId ?? null, duration: o.duration, paused: false, offset: 0, posBase: 0, tickAt: Date.now() }; };
  const enhancer = { sessions: new Map(),
    async prepare(url, opts) { const id = 'id-' + url; prepared.push(url); this.sessions.set(id, { id, progress: 0, queued: opts.queued });
      return { id, done: new Promise((ok, no) => setTimeout(() => fail(url) ? no(new Error('sem vídeo')) : ok({ id, url, duration: 0.05, mode: '480p' }), ms(url))) }; },
    stop(id) { stopped.push(id); this.sessions.delete(id); } };
  return { castor, enhancer, played, stopped, prepared, q: new Queue({ castor, enhancer }) };
}
const ep = (n) => ({ link: n, streamUrl: n, title: n });
const pause = (ms) => new Promise((r) => setTimeout(r, ms));

test('fila: anda quando o vídeo atual, sem melhoria, termina', async () => {
  const { castor, q, played } = fakes();
  await castor.start('direto', 'x');
  castor.request = async () => watchReply(30, { ended: { completed: {} } });
  const watching = castor.watch(castor.cast);
  q.add(ep('ep2'));
  await watching; await pause(20);
  assert.deepEqual(played, ['direto', 'ep2']);
});

test('fila: sair do vídeo pela TV ou perder a TV deixa o próximo esperando o Iniciar', async () => {
  for (const last of [{ ended: { completed: {} } }, { ended: { failed: { code: 'FAILURE_CODE_DEVICE_UNREACHABLE' } } }]) {
    const { castor, q, played } = fakes();
    await castor.start('ep1', 'x', { enhanceId: 'e1', duration: 1000 });
    castor.request = async () => watchReply(30, playhead(100, 1000), last);
    const watching = castor.watch(castor.cast);
    q.add(ep('ep2')); q.add(ep('ep3'));
    await watching; await pause(20);
    assert.deepEqual([played, q.pending?.info.link, q.items.length], [['ep1'], 'ep2', 1]);
  }
});

test('fila: com melhoria, o fim avisado pela TV passa para o próximo uma vez só', async () => {
  const { castor, q, played } = fakes();
  await castor.start('ep1', 'x', { enhanceId: 'e1', duration: 1000 });
  castor.request = async () => watchReply(30, playhead(998, 1000), { ended: { completed: {} } });
  const watching = castor.watch(castor.cast);
  q.add(ep('ep2')); q.add(ep('ep3'));
  await watching; castor.tickEnhance(); await pause(20);
  assert.deepEqual(played, ['ep1', 'ep2']);
});

test('fila: Parar não faz a fila andar', async () => {
  const { castor, q, played } = fakes();
  await castor.start('direto', 'x');
  castor.request = async () => watchReply(30, { ended: { stopped: {} } });
  const watching = castor.watch(castor.cast);
  q.add(ep('ep2'));
  await castor.control('stop');
  await watching; await pause(20);
  assert.deepEqual(played, ['direto']);
});

test('fila: episódio com erro é pulado com aviso', async () => {
  const { castor, q, played } = fakes({ fail: (u) => u === 'ep2' });
  await q.playNow(ep('ep1'));
  q.add(ep('ep2')); q.add(ep('ep3'));
  await pause(60);
  castor.tickEnhance();
  await pause(60);
  assert.deepEqual(played, ['ep1', 'ep3']);
  assert.match(q.error, /ep2.*sem vídeo/);
});

test('fila: TV desligada guarda o episódio pronto em vez de perder a fila', async () => {
  const { castor, q, played } = fakes();
  const start = castor.start;
  castor.start = async () => { throw new Error('Não achei a TV'); };
  q.add(ep('ep1')); q.add(ep('ep2'));
  await pause(40);
  assert.equal(q.pending.info.link, 'ep1');
  assert.deepEqual(q.items.map((i) => i.link), ['ep2']);
  assert.match(q.error, /Não achei a TV/);
  castor.start = start;
  await q.startPending();
  assert.deepEqual(played, ['ep1']);
});

test('melhoria: trocar de episódio ou parar desiste do anterior', async () => {
  const { q, played, stopped } = fakes({ ms: (u) => u === 'ep1' ? 60 : 10 });
  const first = q.playNow(ep('ep1'));
  await pause(5);
  await Promise.all([first, q.playNow(ep('ep2'))]);
  await pause(80);
  assert.deepEqual(played, ['ep2']);
  assert.ok(stopped.includes('id-ep1'));
  const third = q.playNow(ep('ep1'));
  await pause(5);
  assert.equal(q.cancelAll(), true);
  await third; await pause(80);
  assert.deepEqual(played, ['ep2']);
});

test('melhoria: parar enquanto a TV abre o vídeo também para a TV', async () => {
  const { castor, q } = fakes();
  const start = castor.start;
  castor.start = async (...a) => { await pause(30); await start(...a); };
  const playing = q.playNow(ep('ep1'));
  await pause(20);
  q.cancelAll();
  await playing;
  assert.equal(castor.cast.phase, 'ended');
});

test('assistir no PC: devolve o arquivo melhorado sem mexer na TV nem na fila', async () => {
  const { castor, enhancer, q, played, prepared } = fakes();
  const prepare = enhancer.prepare;
  enhancer.prepare = async function (url, opts) { const r = await prepare.call(this, url, opts); this.sessions.get(r.id).dir = 'cache-' + url; return r; };
  const seen = [];
  q.onCast = (i) => seen.push(i.link);
  await castor.start('na-tv', 'x', { duration: 99 });
  q.add({ ...ep('ep2'), cacheKey: 'k2' });
  assert.equal(await q.watch({ ...ep('ep1'), cacheKey: 'k1' }), path.join('cache-ep1', 'index.m3u8'));
  assert.equal(await q.watch({ ...ep('ep2'), cacheKey: 'k2' }), path.join('cache-ep2', 'index.m3u8'));
  assert.deepEqual(prepared, ['ep2', 'ep1']); // o ep2 já vinha sendo preparado pela fila
  assert.deepEqual(played, ['na-tv']);
  assert.deepEqual(seen, ['ep1', 'ep2']);
  assert.equal(q.status()[0].ready, true);
  const third = q.watch({ ...ep('ep3'), cacheKey: 'k3' });
  assert.equal(q.cancelAll(), true);
  assert.equal(await third, null);
});

test('fila: o que entra durante a melhoria espera a vez', async () => {
  const { q, played, prepared } = fakes({ ms: (u) => u === 'ep1' ? 40 : 5 });
  const first = q.playNow(ep('ep1'));
  q.add(ep('ep2'));
  await pause(15);
  assert.deepEqual(prepared, ['ep1']);
  await first; await pause(20);
  assert.deepEqual(played, ['ep1']);
  assert.equal(q.status()[0].ready, true);
});

test('parar pela API cancela uma melhoria que ainda não chegou à TV', async (t) => {
  const { castor, enhancer, played } = fakes({ ms: () => 200 });
  enhancer.cacheInfo = () => ({ count: 0, bytes: 0 });
  const app = createApp({ castor, auth, page: () => '', enhancer });
  await new Promise((r) => app.listen(0, '127.0.0.1', r));
  t.after(() => app.close());
  const base = `http://127.0.0.1:${app.address().port}/api/`, headers = { 'Content-Type': 'application/json', Cookie: `senpaicast=${auth.cookie()}` };
  const go = (url, body) => fetch(base + url, { method: 'POST', headers, body: JSON.stringify(body) });
  const casting = go('cast', { url: 'https://a.com/v.mp4', enhance: true });
  await pause(50);
  assert.ok((await (await fetch(base + 'state', { headers })).json()).enhancing);
  assert.equal((await go('stop', {})).status, 200);
  assert.equal((await casting).status, 200);
  await pause(200);
  assert.deepEqual(played, []);
});

test('seek: posição quebrada vai arredondada, no formato que o Castor aceita', async () => {
  const k = new Castor(''), sent = [];
  k.call = async (m, msg) => { sent.push(msg.position); return {}; };
  k.cast = { id: 'c1', phase: 'casting', position: 0, duration: 1000 };
  await k.control('seek', 642.4580000000001);
  assert.deepEqual(sent, ['642.458s']);
});

test('LocalEnhancer: falhar ou cancelar no início preserva a cópia que já existia', async () => {
  const root = mkdtempSync(path.join(tmpdir(), 'senpaicast-local-'));
  const vid = path.join(root, 'ep1.mkv'), out = path.join(root, 'melhorados', 'ep1.mp4');
  mkdirSync(path.dirname(out));
  writeFileSync(vid, 'x'); writeFileSync(out, 'cópia boa');
  let fail = true;
  const enh = new Enhancer({ ffmpeg: 'nao-existe' });
  enh.probe = async () => { await pause(20); if (fail) throw new Error('ilegível'); return { duration: 1, height: 480, subtitle: null }; };
  enh.encoder = async () => [];
  const local = new LocalEnhancer({ enhancer: enh });
  try {
    local.add(vid, false); await pause(60);
    assert.equal(local.jobs[0].phase, 'failed');
    fail = false;
    const id = local.add(vid, false); await pause(5);
    local.cancel(id); await pause(60);
    assert.equal(local.jobs.at(-1).phase, 'cancelled');
    assert.equal(readFileSync(out, 'utf8'), 'cópia boa');
  } finally { rmSync(root, { recursive: true, force: true }); }
});

test('começar antes do fim: espera uma folga que dure até o episódio acabar', () => {
  assert.equal(canStart(1440, 28, 10), false); // menos de 30 s prontos
  assert.equal(canStart(1440, 32, 21), true); // 1,5x o tempo real
  assert.equal(canStart(1440, 60, 60), false); // no ritmo do vídeo, a TV alcançaria
  assert.equal(canStart(1440, 300, 300), true);
  assert.equal(canStart(null, 300, 10), false);
});

test('começar antes do fim: a lista sai completa e o pedaço que falta espera', async () => {
  assert.equal(livePlaylist(13.5).match(/seg\d{5}\.ts/g).length, 3);
  assert.match(livePlaylist(13.5), /#EXTINF:5\.500,\nseg00002\.ts\n#EXT-X-ENDLIST/);
  const work = mkdtempSync(path.join(tmpdir(), 'senpaicast-live-'));
  try {
    const enh = new Enhancer({ port: 8090 });
    const session = { id: 'x', dir: work, phase: 'transcoding', duration: 9, made: 0 };
    enh.sessions.set('x', session);
    const seg = (n) => writeFileSync(path.join(work, `seg0000${n}.ts`), String(n));
    seg(0);
    assert.equal(String(await enh.serve('x', 'index.m3u8')), livePlaylist(9));
    assert.equal(String(await enh.serve('x', 'seg00000.ts')), '0');
    assert.deepEqual(JSON.parse(await enh.serve('x', 'ready')), { seconds: 4, done: false });
    const last = enh.serve('x', 'seg00001.ts');
    seg(1); seg(2);
    assert.equal(await Promise.race([last, pause(300)]), undefined);
    session.phase = 'ready';
    assert.equal(String(await last), '12'); // o último leva a sobra
    session.phase = 'transcoding'; session.made = 1;
    const given = enh.serve('x', 'seg00001.ts');
    enh.stop('x');
    assert.equal(await given, null);
  } finally { rmSync(work, { recursive: true, force: true }); }
});

test('começar antes do fim: a TV toca, a fila espera a placa e a falha no meio aparece', async () => {
  const { castor, enhancer, q, played, prepared } = fakes();
  let finish, breakIt;
  const prepare = enhancer.prepare;
  enhancer.prepare = async function (url, opts) {
    if (!url.startsWith('vivo')) return prepare.call(this, url, opts);
    this.sessions.set(url, { id: url, phase: 'transcoding', progress: 0 });
    const r = { id: url, url, duration: 99, mode: 'x' };
    return { id: url, started: Promise.resolve(r), done: new Promise((ok, no) => { finish = () => ok(r); breakIt = () => no(new Error('caiu')); }) };
  };
  await q.playNow({ ...ep('vivo1'), live: true });
  q.add(ep('ep2'));
  await pause(10);
  assert.deepEqual([played, prepared], [['vivo1'], []]);
  finish(); await pause(10);
  assert.deepEqual(prepared, ['ep2']);
  q.clear();
  await q.playNow({ ...ep('vivo2'), live: true });
  breakIt(); await pause(10);
  assert.equal(castor.cast.phase, 'failed');
  assert.match(q.error, /parou no meio.*caiu/);
  assert.equal(await q.watch({ ...ep('vivo3'), live: true }), 'vivo3');
  assert.equal(q.cancelAll(), true);
});

test('pedido: na TV vai até 1080p, e o Real-ESRGAN nunca começa antes do fim', () => {
  const make = (body, tv) => queueItem('l', body, { streamUrl: 's' }, tv);
  assert.equal(make({ quality: 2160 }, true).quality, 1080);
  assert.equal(make({ quality: 2160 }, false).quality, 2160);
  assert.equal(make({ quality: 5 }, false).quality, 1080);
  const slow = make({ engine: 'esrgan', live: true, fast: true }, false);
  assert.deepEqual([slow.engine, slow.live, slow.fast], ['esrgan', false, false]);
  assert.equal(make({ live: true }, true).live, true);
  assert.equal(make({}, true).cacheKey, cacheKeyFor('l', undefined, false));
  assert.equal(new Set([{}, { quality: 720 }, { engine: 'esrgan' }].map((b) => make(b, false).cacheKey)).size, 3);
});

test('Real-ESRGAN: separa as imagens mesmo cortadas no meio', async () => {
  const a = Buffer.from('ffd8ff01ffd9', 'hex'), b = Buffer.from('ffd8ff0203ffd9', 'hex'), all = Buffer.concat([a, b, a]);
  for (const size of [1, 5, 99]) {
    const got = [];
    for await (const x of jpegs((async function* () { for (let i = 0; i < all.length; i += size) yield all.subarray(i, i + size); })())) got.push(x.toString('hex'));
    assert.deepEqual(got, [a, b, a].map((x) => x.toString('hex')));
  }
});

test('Anime4K: pedir de novo o episódio que está sendo melhorado não apaga a pasta em uso', async () => {
  const cacheDir = mkdtempSync(path.join(tmpdir(), 'senpaicast-uso-')), dir = path.join(cacheDir, 'k');
  mkdirSync(dir); writeFileSync(path.join(dir, 'seg00000.ts'), 'na tv');
  const enh = new Enhancer({ cacheDir, ffmpeg: 'nao-existe', ffprobe: 'nao-existe' });
  enh.sessions.set('tv', { id: 'tv', dir, phase: 'transcoding', cached: true });
  enh.probe = async () => ({ duration: 10, height: 720 });
  await (await enh.prepare('ep.mkv', { cacheKey: 'k' })).done.catch(() => {});
  assert.equal(readFileSync(path.join(dir, 'seg00000.ts'), 'utf8'), 'na tv');
  rmSync(cacheDir, { recursive: true, force: true });
});

test('ao abrir, apaga só o que ficou pela metade', () => {
  const dir = mkdtempSync(path.join(tmpdir(), 'senpaicast-limpeza-'));
  const cacheDir = path.join(dir, 'cache');
  for (const [d, f] of [['meio', 'seg00000.ts'], ['pronto', 'meta.json']]) { mkdirSync(path.join(cacheDir, d), { recursive: true }); writeFileSync(path.join(cacheDir, d, f), 'x'); }
  for (const f of ['senpaicast-src-1.bin', 'outro.txt']) writeFileSync(path.join(dir, f), 'x');
  for (const d of ['senpaicast-a4k-1', 'senpaicast-local-1']) mkdirSync(path.join(dir, d));
  new Enhancer({ cacheDir }).cleanLeftovers(dir);
  assert.deepEqual([readdirSync(cacheDir), readdirSync(dir).sort()], [['pronto'], ['cache', 'outro.txt']]);
  rmSync(dir, { recursive: true, force: true });
});

// ---- Agentes de avaliação de sites ----
// Resposta falsa de vídeo: status 206 com um pedaço, como um servidor que aceita Range.
const videoRes = () => ({
  status: 206,
  headers: new Headers({ 'content-type': 'video/mp4' }),
  body: { getReader: () => ({ read: async () => ({ value: new Uint8Array([1, 2, 3]), done: false }), cancel: async () => {} }) },
});
const htmlRes = (body) => ({ ok: !!body, status: body ? 200 : 404, text: async () => body ?? '', headers: new Headers() });

test('agentes: links diretos viram lista de episódios', () => {
  assert.ok(isDirectVideo('https://od.lk/abc'));
  assert.ok(isDirectVideo('https://x.com/v/ep.MP4?t=1'));
  assert.ok(!isDirectVideo('https://x.com/pagina'));
  const html = `<html><head><meta property="og:site_name" content="Fansub Legal"></head><body>
    <a href="https://od.lk/abc123">Episódio 1</a>
    <a href="/videos/anime-episodio-2.mp4">2</a>
    <a href="/pagina/2">próxima</a>
    <a href="https://od.lk/abc123">repetido</a></body></html>`;
  const eps = parseDirectLinks(html, 'https://fansub.example');
  assert.equal(eps.length, 2);
  assert.equal(eps[0].id, 'https://od.lk/abc123');
  assert.equal(eps[0].title, null); // "Episódio 1" é rótulo, não título
  assert.equal(eps[1].id, 'https://fansub.example/videos/anime-episodio-2.mp4');
  assert.equal(eps[1].number, 2);
});

test('agentes: SiteStore persiste, normaliza www e remove', () => {
  const file = path.join(dir, 'sites-persist.json');
  const s1 = new SiteStore(file);
  s1.upsert('www.Exemplo.TO', 'Exemplo', 'wp', 'https://exemplo.to', 'https://exemplo.to/anime/x', 3);
  const s2 = new SiteStore(file);
  assert.equal(s2.forHost('exemplo.to').name, 'Exemplo');
  assert.ok(s2.forHost('www.exemplo.to'));
  assert.equal(s2.publicList().filter((s) => s.builtin).length, 6);
  s2.remove('exemplo.to');
  assert.equal(new SiteStore(file).forHost('exemplo.to'), null);
});

test('agentes: avaliam WordPress + Blogger e cadastram o site sozinho', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const sites = new SiteStore();
  const pages = {
    'https://novo.to/anime/novo': `<html><head><meta property="og:site_name" content="Animes Novo"></head><body>
      <div class="episode-card" data-episode-number="1" data-episode-title="Começo"><a href="/episodio/novo-episodio-1">1</a></div>
      <div class="episode-card" data-episode-number="2"><a href="/episodio/novo-episodio-2">2</a></div></body></html>`,
    'https://novo.to/episodio/novo-episodio-1': '<iframe src="https://www.blogger.com/video.g?token=abc"></iframe>',
    'https://www.blogger.com/video.g?token=abc': 'var urls = ["https://redirector.googlevideo.com/videoplayback?id=x\\u0026itag=22\\u0026source=blogger"];',
  };
  global.fetch = async (url) => String(url).startsWith('https://redirector.googlevideo.com/') ? videoRes() : htmlRes(pages[String(url)]);

  const r = await probeSite('https://novo.to/anime/novo', sites);
  assert.ok(r.ok);
  assert.equal(r.site.kind, 'wp');
  assert.equal(r.site.name, 'Animes Novo');
  assert.equal(r.site.episodes, 2);
  assert.ok(sites.forHost('www.novo.to'));
  assert.ok(r.report.every((v) => v.ok));

  // Cadastrado, resolve como os nativos: lista pra escolher e stream do escolhido.
  const choose = await resolveLink('https://novo.to/anime/novo', undefined, undefined, sites);
  assert.equal(choose.choose.episodes.length, 2);
  const one = await resolveLink('https://novo.to/anime/novo', 'https://novo.to/episodio/novo-episodio-1', undefined, sites);
  assert.ok(one.streamUrl.startsWith('https://redirector.googlevideo.com/'));
  assert.equal(one.delivery, 'DELIVERY_SERVE');
  assert.equal((await resolveLink('https://novo.to/episodio/novo-episodio-1', undefined, undefined, sites)).delivery, 'DELIVERY_SERVE');

  // Link desconhecido passa pelos agentes na hora e já volta com a lista.
  const auto = await resolveLink('https://novo.to/anime/novo', undefined, undefined, new SiteStore());
  assert.equal(auto.choose.episodes.length, 2);

  // Página sem vídeo: reprova e não cadastra.
  pages['https://vazio.to/anime/x'] = '<html><body>nada aqui</body></html>';
  const bad = await probeSite('https://vazio.to/anime/x', sites);
  assert.ok(!bad.ok);
  assert.ok(bad.report.length >= 2);
  assert.equal(sites.forHost('vazio.to'), null);

  // Site nativo não precisa de cadastro.
  const nat = await probeSite('https://animefire.one/anime/abc', sites);
  assert.ok(nat.ok && nat.site === null && nat.report[0].agent === 'native');
});

test('agentes: avaliam links diretos e o episódio escolhido vira stream', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const sites = new SiteStore();
  const pages = {
    'https://direto.to/anime/show': `<html><head><meta property="og:site_name" content="Fansub Direto"></head><body>
      <a href="https://od.lk/ep1">Episódio 1</a><a href="/v/show-episodio-2.mp4">2</a><a href="/pagina/2">próxima</a></body></html>`,
  };
  global.fetch = async (url) => {
    const u = String(url);
    if (u.startsWith('https://od.lk/') || u.endsWith('.mp4')) return videoRes();
    return htmlRes(pages[u]);
  };
  const r = await probeSite('https://direto.to/anime/show', sites);
  assert.ok(r.ok && r.site.kind === 'direct' && r.site.episodes === 2);
  const choose = await resolveLink('https://direto.to/anime/show', undefined, undefined, sites);
  assert.equal(choose.choose.episodes[1].number, 2);
  const one = await resolveLink('https://direto.to/anime/show', 'https://od.lk/ep1', undefined, sites);
  assert.equal(one.streamUrl, 'https://od.lk/ep1');
  await assert.rejects(resolveLink('https://direto.to/anime/show', 'https://evil.com/pagina', undefined, sites), /Episódio inválido/);
  // Vídeo que não abre reprova o agente (não cadastra).
  global.fetch = async (url) => String(url).startsWith('https://od.lk/') ? { status: 403, headers: new Headers(), body: null } : htmlRes(pages[String(url)]);
  const blocked = await probeSite('https://direto.to/anime/show', new SiteStore());
  assert.ok(!blocked.ok && blocked.report.some((v) => v.agent === 'direct' && !v.ok));
});

test('TopAnimes: lista de episódios, players e stream pelo JSON do Vidstreaming', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const EP = 'https://topanimes.org/episodio/kyoufu-collector-episodio-12/';
  const animeHtml = `<html><head><title>Assistir Kyoufu Collector Online em PT-BR - TOPANIMES.ORG</title></head><body><ul class='episodios'>
    <li class='mark-2' data-id='2'><div class='numerando'>1 - 2</div><div class='episodiotitle'><a href='https://topanimes.org/episodio/kyoufu-collector-episodio-2/'>Episódio 2</a> <span class='date'>10/10/26</span></div></li>
    <li class='mark-1' data-id='1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='https://topanimes.org/episodio/kyoufu-collector-episodio-1/'>Episódio 1</a></div></li></ul></body></html>`;
  const epHtml = `<html><body><div id='dooplay_player_content'>
    <div id='source-player-trailer' class='source-box'><div class='pframe'></div></div>
    <div id='source-player-1' class='source-box'><div class='pframe'><iframe class='metaframe' src='https://ru-boyceta.booonceivu.shop/?id=video/x.aaa.mp4'></iframe></div></div>
    <div id='source-player-2' class='source-box'><div class='pframe'><iframe class='metaframe' src='https://lara151wqe5113115das.booonceivu.shop/?id=l2t&img=a.jpg'></iframe></div></div>
    <div id='source-player-3' class='source-box'><div class='pframe'><iframe src='https://topanimes.org/aviso/?url=https%3A%2F%2Ffsst.online%2Fembed%2F1112229'></iframe></div></div>
  </div></body></html>`;
  const seen = [];
  global.fetch = async (url, opts = {}) => {
    const h = opts.headers ?? {};
    seen.push([String(url), h.Referer ?? null, h.Accept ?? null]);
    if (String(url) === 'https://topanimes.org/animes/kyoufu-collector/') return htmlRes(animeHtml);
    if (String(url) === EP) return htmlRes(epHtml);
    if (String(url).startsWith('https://lara151wqe5113115das.booonceivu.shop/')) {
      assert.equal(h.Referer, EP, 'o JSON do player exige o Referer do episódio');
      assert.equal(h.Accept, 'application/json');
      return { ok: true, status: 200, headers: new Headers({ 'content-type': 'application/json' }), text: async () => JSON.stringify({ status: 'success', midias: [
        { qualidade: 'FD', url: 'https://cdn.example/fd.m3u8' },
        { qualidade: 'SD', url: 'https://cdn.example/sd.m3u8' },
        { qualidade: 'LD', url: 'https://cdn.example/ld.m3u8' },
      ] }) };
    }
    if (String(url).startsWith('https://ru-boyceta.booonceivu.shop/')) return htmlRes('<html>jwplayer</html>');
    return htmlRes(null);
  };

  assert.equal(topanimesKind('https://topanimes.org/animes/kyoufu-collector/'), 'anime');
  assert.equal(topanimesKind(EP), 'episode');
  assert.equal(topanimesKind('https://topanimes.org/'), null);
  assert.equal(topanimesKind('https://evil.com/animes/x/'), null);
  assert.deepEqual(topanimesPlayerFrames(epHtml).map((u) => new URL(u).hostname), ['ru-boyceta.booonceivu.shop', 'lara151wqe5113115das.booonceivu.shop', 'topanimes.org']);
  assert.equal(topanimesParseEpisodes(animeHtml, 'https://topanimes.org').length, 2);

  const choose = await resolveLink('https://topanimes.org/animes/kyoufu-collector/', undefined, undefined, null);
  assert.equal(choose.choose.title, 'Kyoufu Collector');
  assert.deepEqual(choose.choose.episodes.map((e) => [e.number, e.id]), [
    [1, 'https://topanimes.org/episodio/kyoufu-collector-episodio-1/'],
    [2, 'https://topanimes.org/episodio/kyoufu-collector-episodio-2/'],
  ]);
  assert.equal(choose.choose.episodes[0].title, null); // "Episódio 1" é rótulo

  const one = await resolveLink('https://topanimes.org/animes/kyoufu-collector/', EP, undefined, null);
  assert.equal(one.streamUrl, 'https://cdn.example/sd.m3u8'); // SD = 720p, a melhor
  assert.equal(one.format, 'hls');
  assert.equal(one.referer, 'https://lara151wqe5113115das.booonceivu.shop/?id=l2t&img=a.jpg');
  assert.equal(one.headers.Referer, one.referer);
  assert.equal(one.delivery, undefined); // HLS abre sem Referer; o Castor decide se serve
  assert.equal(one.cacheTag, 'tap4');
  const direct = await resolveLink(EP, undefined, undefined, null);
  assert.equal(direct.streamUrl, 'https://cdn.example/sd.m3u8');

  await assert.rejects(resolveLink('https://topanimes.org/animes/kyoufu-collector/', 'https://evil.com/x', undefined, null), /Episódio inválido/);
  await assert.rejects(resolveLink('https://topanimes.org/', undefined, undefined, null), /No TopAnimes/);
  assert.equal(wpSite('https://topanimes.org/animes/x/', null), null);
});

test('TopAnimes: MP4 1080p do jwplayer com Referer e legendas do JSON', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const EP = 'https://topanimes.org/episodio/black-clover-2-episodio-1/';
  const PLAYER = 'https://player.booonceivu.shop/?poxy=b-1/73223/2/leg/01.mp4&img=a.jpg';
  const MP4 = 'https://rota2-v2.rota-33-sp.booonceivu.shop/abc?token=xyz&ht=video/mp4';
  const JSON_PLAYER = 'https://lara151wqe5113115das.booonceivu.shop/?id=Black-Clover/1';
  const VTT_PT = 'https://lara151wqe5113115das.booonceivu.shop/legenda.vtt?url=x_pt.srt';
  const VTT_EN = 'https://lara151wqe5113115das.booonceivu.shop/legenda.vtt?url=x_en.srt';
  const epHtml = `<div id='source-player-1' class='source-box'><div class='pframe'><iframe src='${PLAYER.replace(/&/g, '&amp;')}'></iframe></div></div>
    <div id='source-player-2' class='source-box'><div class='pframe'><iframe src='${JSON_PLAYER}'></iframe></div></div>`;
  const playerHtml = `<script>var V="${MP4}",T="mp4";var p=jwplayer("player").setup({sources:[{file:V,type:T}]});</script>`;
  let mp4Blocked = false;
  global.fetch = async (url, opts = {}) => {
    const h = opts.headers ?? {};
    if (String(url) === EP) return htmlRes(epHtml);
    if (String(url) === PLAYER) return { ok: true, status: 200, headers: new Headers({ 'content-type': 'text/html' }), text: async () => playerHtml };
    if (String(url) === JSON_PLAYER) {
      assert.equal(h.Referer, EP, 'o JSON do player exige o Referer do episódio');
      return { ok: true, status: 200, headers: new Headers({ 'content-type': 'application/json' }), text: async () => JSON.stringify({
        status: 'success',
        midias: [{ qualidade: 'SD', url: 'https://cdn.example/sd.m3u8' }, { qualidade: 'FD', url: 'https://cdn.example/fd.m3u8' }],
        legendas: [{ label: 'English', url: VTT_EN }, { label: 'Português', url: VTT_PT }, { label: 'Outro', url: 'https://x.example/o.srt' }],
      }) };
    }
    if (String(url) === MP4) {
      assert.equal(h.Referer, PLAYER, 'a CDN do 1080p só abre com o Referer da página do player');
      assert.equal(h['Sec-Fetch-Dest'], 'video', 'e com Sec-Fetch-Dest: video (Akamai do ep 13)');
      assert.equal(h['Sec-Fetch-Mode'], 'no-cors', 'e Sec-Fetch-Mode (a Akamai recusa sem ele)');
      assert.equal(h.Range, 'bytes=0-0');
      if (mp4Blocked) return { ok: false, status: 403, headers: new Headers({ 'content-type': 'text/plain' }), text: async () => 'Access Denied' };
      return { ok: true, status: 206, headers: new Headers({ 'content-type': 'video/mp4' }), body: new ReadableStream({ start(c) { c.close(); } }), text: async () => '' };
    }
    return htmlRes(null);
  };

  assert.deepEqual(topanimesPlayerVideos(playerHtml), [{ url: MP4, label: null }]);
  assert.deepEqual(topanimesPlayerVideos('<script>jwplayer("p").setup({sources:[{"file":"https:\\/\\/cdn.example\\/1080.mp4","type":"video\\/mp4","label":"1080p"}]});</script>'), [{ url: 'https://cdn.example/1080.mp4', label: '1080p' }]);
  assert.equal(topanimesLang('Português'), 'pt');
  assert.equal(topanimesLang('简体中文'), 'zh');
  assert.equal(topanimesLang('Outro'), null);

  const one = await resolveLink(EP, undefined, undefined, null);
  assert.equal(one.streamUrl, MP4); // o MP4 1080p vence o HLS 720p
  assert.equal(one.format, undefined); // MP4 progressivo, não HLS
  assert.equal(one.delivery, 'DELIVERY_SERVE'); // a CDN exige Referer: o Castor serve a TV
  assert.equal(one.referer, PLAYER);
  assert.equal(one.headers.Referer, PLAYER);
  assert.equal(typeof one.headers['User-Agent'], 'string');
  assert.equal(one.headers['Sec-Fetch-Dest'], 'video'); // o Castor repete o header exigido pela CDN
  assert.equal(one.headers['Sec-Fetch-Mode'], 'no-cors');
  // O MP4 do 1º player já é hardsub PT-BR: as legendas do JSON só valem pro HLS.
  assert.equal(one.captions, undefined);
  assert.equal(one.subtitle, undefined);
  assert.equal(one.cacheTag, 'tap4');

  // CDN do MP4 bloqueada (403): cai pro HLS do JSON, aí sim com legendas.
  mp4Blocked = true;
  const fb = await resolveLink(EP, undefined, undefined, null);
  assert.equal(fb.streamUrl, 'https://cdn.example/sd.m3u8');
  assert.equal(fb.format, 'hls');
  assert.equal(fb.referer, JSON_PLAYER);
  assert.equal(fb.headers.Referer, JSON_PLAYER);
  assert.deepEqual(fb.captions, [
    { url: VTT_EN, language: 'en', name: 'English' },
    { url: VTT_PT, language: 'pt', name: 'Português' },
  ]);
  assert.equal(fb.subtitle, VTT_PT);

  // O stream HLS vai pro Castor com headers (Referer) e legendas (WebVTT).
  const k = new Castor('');
  let sent;
  k.findTv = async () => ({ id: 'tv1' });
  k.call = async (m, msg) => { sent = msg; return { castId: 'c1' }; };
  k.watch = async () => {};
  await k.start(EP, fb.streamUrl, { delivery: fb.delivery, headers: fb.headers, captions: fb.captions });
  assert.deepEqual(sent.source, { stream: { url: 'https://cdn.example/sd.m3u8', headers: fb.headers, captions: fb.captions } });
});

test('TopAnimes: protetor (tap_secure_issue → player.php) libera MP4 1080p e legendas', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const EP = 'https://topanimes.org/episodio/black-clover-2-episodio-13/';
  const MP4 = 'https://cdn1-img.png.booonceivu.shop/video/x.aaa.mp4?X-Amz-Signature=1';
  const HLS = 'https://cdn.example/sd.m3u8';
  const VTT_PT = 'https://lara151.example/legenda.vtt?url=x_pt.srt';
  const VTT_EN = 'https://lara151.example/legenda.vtt?url=x_en.srt';
  const P1 = 'https://topanimes.org/player.php?id=p1';
  const P2 = 'https://topanimes.org/player.php?id=p2';
  const F1 = 'https://ru-boyceta.booonceivu.shop/?id=video/x.aaa.mp4&img=a.jpg';
  const F2 = 'https://lara151.example/?id=Black-Clover/13';
  const EP_ID = '722881';
  const NONCE = 'n0nce';
  const epHtml = `<div class="tap-episode-player" id="tap-episode-player"><div id="playcontainer" class="play"></div>
    <div class="tap-episode-servers"><span class="tap-episode-servers-label">SERVIDORES</span>
    <button type="button" class="tap-open" data-num="1">Zuplay</button><button type="button" class="tap-open" data-num="2">Vidstreaming</button></div></div>
    <script>(function(){let d=new URLSearchParams({action:"tap_secure_issue",episode:"${EP_ID}",num:selected.dataset.num,nonce:"${NONCE}"});fetch("https://topanimes.org/wp-admin/admin-ajax.php",{method:"POST",body:d});})();</script>`;
  const jsonRes = (obj, status = 200, extraHeaders = {}) => ({
    ok: status >= 200 && status < 300, status, headers: new Headers({ 'content-type': 'application/json', ...extraHeaders }),
    text: async () => JSON.stringify(obj), json: async () => obj,
  });
  const pageRes = (body, status = 200, extraHeaders = {}, location = null) => ({
    ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'text/html', ...(location ? { location } : {}), ...extraHeaders }),
    text: async () => body,
  });
  let mp4Blocked = false;
  let unlockOnce = true;
  global.fetch = async (url, opts = {}) => {
    const u = String(url);
    const h = opts.headers ?? {};
    const form = opts.body instanceof URLSearchParams ? opts.body : null;
    if (u === EP) return pageRes(epHtml);
    if (u === 'https://topanimes.org/wp-admin/admin-ajax.php') {
      assert.equal(opts.method, 'POST');
      assert.equal(h.Referer, EP);
      assert.equal(h.Origin, 'https://topanimes.org');
      assert.equal(form.get('action'), 'tap_secure_issue');
      assert.equal(form.get('episode'), EP_ID);
      assert.equal(form.get('nonce'), NONCE);
      const num = form.get('num');
      return jsonRes({ success: true, data: { url: `https://www.metilinksemvoce.site/topanimes.php?go=${num}` } });
    }
    if (u.startsWith('https://www.metilinksemvoce.site/topanimes.php?go=')) {
      const num = u.split('go=')[1];
      assert.equal(h.Referer, EP);
      assert.equal(opts.redirect, 'manual');
      return pageRes(`<script>var destination="/bridge.php?u=${encodeURIComponent(`https://formadeganhardinheiro.net/topanimeshd.php?token=tok${num}`)}";</script>`, 200, { 'set-cookie': `xbr_mp_sid_v1=abc${num}; path=/` });
    }
    if (u.startsWith('https://www.metilinksemvoce.site/bridge.php?')) {
      const num = new URL(u).searchParams.get('u').match(/token=tok(\d)/)[1];
      assert.ok(h.Cookie?.includes(`xbr_mp_sid_v1=abc${num}`), 'leva o cookie do protetor pro bridge');
      return pageRes('', 302, {}, `https://formadeganhardinheiro.net/topanimeshd.php?token=tok${num}`);
    }
    if (u.startsWith('https://formadeganhardinheiro.net/topanimeshd.php?')) {
      const num = /token=tok(\d)/.exec(u)[1];
      if (u.includes('unlock=1')) {
        assert.equal(h.Accept, 'application/json');
        assert.ok(h.Cookie?.includes(`PHPSESSID=s${num}`), 'o unlock usa a sessão (PHPSESSID) da página do timer');
        if (num === '1' && unlockOnce) { unlockOnce = false; return jsonRes({ ok: false, wait: 0.01 }, 425); }
        return jsonRes({ ok: true, proplayer: num === '1' ? P1 : P2 });
      }
      return pageRes('<title>Preparando player...</title>', 200, { 'set-cookie': `PHPSESSID=s${num}; path=/` });
    }
    if (u === P1) return pageRes(`<iframe src="${F1.replace(/&/g, '&amp;')}"></iframe>`);
    if (u === P2) return pageRes(`<iframe src="${F2}"></iframe>`);
    if (u === F1) return pageRes(`<script>jwplayer("p").setup({sources:[{"file":"${MP4}","type":"video/mp4","label":"1080p"}]});</script>`);
    if (u === F2) {
      assert.equal(h.Referer, P2);
      assert.equal(h.Accept, 'application/json');
      return jsonRes({
        status: 'success',
        midias: [{ qualidade: 'SD', url: HLS }, { qualidade: 'FD', url: 'https://cdn.example/fd.m3u8' }],
        legendas: [{ label: 'English', url: VTT_EN }, { label: 'Português', url: VTT_PT }, { label: 'Outro', url: 'https://x.example/o.srt' }],
      });
    }
    if (u === MP4) {
      assert.equal(h.Referer, P1, 'a CDN do 1080p só abre com o Referer do player.php');
      assert.equal(h['Sec-Fetch-Dest'], 'video');
      assert.equal(h['Sec-Fetch-Mode'], 'no-cors');
      assert.equal(h.Range, 'bytes=0-0');
      if (mp4Blocked) return { ok: false, status: 403, headers: new Headers({ 'content-type': 'text/plain' }), text: async () => 'Access Denied' };
      return { ok: true, status: 206, headers: new Headers({ 'content-type': 'video/mp4' }), text: async () => '' };
    }
    return pageRes('', 404);
  };

  assert.deepEqual(protectorAccess(epHtml, EP), { episode: EP_ID, nonce: NONCE, nums: ['1', '2'], ajaxUrl: 'https://topanimes.org/wp-admin/admin-ajax.php' });
  assert.equal(protectorAccess('<html><body>sem protetor</body></html>', EP), null);

  const steps = [];
  const one = await resolveLink(EP, undefined, undefined, null, (m) => steps.push(m));
  assert.equal(one.streamUrl, MP4); // MP4 1080p do 1º servidor vence o HLS 720p
  assert.equal(one.delivery, 'DELIVERY_SERVE');
  assert.equal(one.referer, P1);
  assert.equal(one.headers.Referer, P1);
  assert.equal(one.headers['Sec-Fetch-Dest'], 'video');
  assert.equal(one.headers['Sec-Fetch-Mode'], 'no-cors');
  // O MP4 1080p já vem com legenda PT-BR embutida (hardsub): não queima a VTT do 2º servidor.
  assert.equal(one.captions, undefined);
  assert.equal(one.subtitle, undefined);
  assert.equal(one.cacheTag, 'tap4');
  assert.ok(steps.some((m) => m.includes('Passando pelo protetor do TopAnimes')));
  assert.ok(steps.some((m) => /Aguardando o protetor liberar o player… \d+s/.test(m)));
  assert.ok(steps.some((m) => m.includes('Abrindo o player do TopAnimes')));
  assert.ok(steps.some((m) => m.includes('Conferindo o vídeo em 1080p')));
  assert.ok(!steps.some((m) => m.includes('plano B')));

  // CDN do MP4 bloqueada (403): cai pro HLS do JSON do 2º servidor, com legendas.
  mp4Blocked = true;
  const steps2 = [];
  const fb = await resolveLink(EP, undefined, undefined, null, (m) => steps2.push(m));
  assert.equal(fb.streamUrl, HLS);
  assert.equal(fb.format, 'hls');
  assert.equal(fb.referer, F2);
  assert.equal(fb.headers.Referer, F2);
  assert.deepEqual(fb.captions, [
    { url: VTT_EN, language: 'en', name: 'English' },
    { url: VTT_PT, language: 'pt', name: 'Português' },
  ]);
  assert.equal(fb.subtitle, VTT_PT);
  assert.equal(fb.cacheTag, 'tap4');
  assert.ok(steps2.some((m) => m.includes('plano B')));
});

test('agentes: players do site (lista DooPlay + iframe JSON/jwplayer) cadastram sozinhos', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const store = new SiteStore();
  const site = 'https://novoplayer.to';
  const ep1 = site + '/episodio/show-episodio-1/';
  const pages = {
    [site + '/animes/show/']: `<html><head><title>Assistir Show Online em PT-BR - NOVOPLAYER.TO</title></head><body><ul class='episodios'>
      <li class='mark-1' data-id='1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='${ep1}'>Episódio 1</a></div></li>
      <li class='mark-2' data-id='2'><div class='numerando'>1 - 2</div><div class='episodiotitle'><a href='${site}/episodio/show-episodio-2/'>Episódio 2</a></div></li></ul></body></html>`,
    [ep1]: `<html><body><div id='dooplay_player_content'>
      <div id='source-player-1' class='source-box'><div class='pframe'><iframe src='https://zuplayer.example/?id=video/x.mp4'></iframe></div></div>
      <div id='source-player-2' class='source-box'><div class='pframe'><iframe src='${site}/aviso/?url=${encodeURIComponent('https://jsonplayer.example/?id=abc')}'></iframe></div></div>
      <div id='source-player-3' class='source-box'><div class='pframe'><iframe src='https://externo.example/embed/1'></iframe></div></div>
    </div></body></html>`,
    'https://zuplayer.example/?id=video/x.mp4': '<html><script>jwplayer("p").setup({ sources: [{"file":"https://blocked.example/zu.mp4","type":"video/mp4"}] });</script></html>',
    'https://jsonplayer.example/?id=abc': JSON.stringify({ status: 'success', midias: [
      { qualidade: 'SD', url: 'https://cdn.example/sd.m3u8?t=1' },
      { qualidade: 'FD', url: 'https://cdn.example/fd.m3u8?t=1' },
    ] }),
    'https://externo.example/embed/1': '<html>sem vídeo aqui</html>',
  };
  const seen = [];
  global.fetch = async (url, opts = {}) => {
    const u = String(url), h = opts.headers ?? {};
    seen.push([u, h.Referer ?? null, h.Accept ?? null]);
    if (u === 'https://blocked.example/zu.mp4') return { status: 403, headers: new Headers(), body: null };
    if (u.startsWith('https://cdn.example/')) return { status: 200, headers: new Headers({ 'content-type': 'application/vnd.apple.mpegurl' }),
      body: { getReader: () => ({ read: async () => ({ value: Buffer.from('#EXTM3U\n#EXT-X-VERSION:3\n'), done: false }), cancel: async () => {} }) } };
    return htmlRes(pages[u]);
  };

  assert.ok(isEpisodeLikeUrl(ep1));
  assert.ok(!isEpisodeLikeUrl(site + '/animes/show/'));
  assert.deepEqual(iframeSrcs(pages[ep1], ep1), ['https://zuplayer.example/?id=video/x.mp4', 'https://jsonplayer.example/?id=abc', 'https://externo.example/embed/1']); // aviso desembrulhado
  assert.equal(parseDooPlayEpisodes(pages[site + '/animes/show/'], site).length, 2);
  assert.deepEqual(mediaUrlsFromJson(pages['https://jsonplayer.example/?id=abc']), ['https://cdn.example/sd.m3u8?t=1', 'https://cdn.example/fd.m3u8?t=1']);
  assert.deepEqual(mediaUrlsFromHtml(pages['https://zuplayer.example/?id=video/x.mp4']), ['https://blocked.example/zu.mp4']);

  const r = await probeSite(site + '/animes/show/', store);
  assert.ok(r.ok, JSON.stringify(r.report));
  assert.equal(r.site.kind, 'players');
  assert.equal(r.site.episodes, 2);
  assert.ok(r.report.some((v) => v.agent === 'players' && v.ok));
  // O player JSON recebeu o Referer do episódio e Accept JSON.
  assert.ok(seen.some(([u, ref, acc]) => u === 'https://jsonplayer.example/?id=abc' && ref === ep1 && acc === 'application/json'));
  // O mp4 do jwplayer (403) foi testado e pulado até achar o HLS que abre.
  assert.ok(seen.some(([u]) => u === 'https://blocked.example/zu.mp4'));

  const choose = await resolveLink(site + '/animes/show/', undefined, undefined, store);
  assert.equal(choose.choose.title, 'Show');
  assert.equal(choose.choose.episodes.length, 2);
  const one = await resolveLink(site + '/animes/show/', ep1, undefined, store);
  assert.equal(one.streamUrl, 'https://cdn.example/sd.m3u8?t=1'); // primeira mídia do JSON (melhor qualidade)
  assert.equal(one.format, 'hls');
  const direct = await resolveLink(ep1, undefined, undefined, store);
  assert.equal(direct.streamUrl, 'https://cdn.example/sd.m3u8?t=1');
  await assert.rejects(resolveLink(site + '/animes/show/', 'https://outro.example/episodio/x/', undefined, store), /Episódio inválido/);

  // Página de episódio colada direto também é avaliada e cadastra.
  const epProbe = await probeSite(ep1, new SiteStore());
  assert.ok(epProbe.ok && epProbe.site.kind === 'players' && epProbe.site.episodes === 1);
});

test('agentes: player com HLS no JSON e MP4 1080p no HTML (Referer + legendas) cadastra e resolve assim', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const store = new SiteStore();
  const site = 'https://duplo.example';
  const ep1 = site + '/episodio/show-episodio-1/';
  const player = site + '/player/?id=1';
  const mp4 = 'https://cdn.duplo.example/1080.mp4';
  const mp4b = 'https://cdn.duplo.example/720.mp4';
  const sd = 'https://cdn.duplo.example/sd.m3u8';
  const pt = 'https://cdn.duplo.example/pt.vtt';
  const en = 'https://cdn.duplo.example/en.vtt';
  const seen = [];
  const pages = {
    [site + '/animes/show/']: `<html><head><title>Assistir Show Online em PT-BR - DUPLO</title></head><body><ul class='episodios'><li class='mark-1'><div class='episodiotitle'><a href='${ep1}'>Episódio 1</a></div></li></ul></body></html>`,
    [ep1]: `<html><body><div id='source-player-1'><div class='pframe'><iframe src='${player}'></iframe></div></div></body></html>`,
  };
  global.fetch = async (url, opts = {}) => {
    const u = String(url), h = opts.headers ?? {};
    seen.push([u, h.Referer ?? null, h.Accept ?? null, h['Sec-Fetch-Dest'] ?? null]);
    if (u === mp4) {
      if (h.Referer === player && h['Sec-Fetch-Dest'] === 'video' && h['Sec-Fetch-Mode'] === 'no-cors') return videoRes();
      return { status: 403, headers: new Headers({ 'content-type': 'text/plain' }), body: null };
    }
    if (u === mp4b) return videoRes();
    if (u === sd) return { status: 200, headers: new Headers({ 'content-type': 'application/vnd.apple.mpegurl' }),
      body: { getReader: () => ({ read: async () => ({ value: Buffer.from('#EXTM3U\n'), done: false }), cancel: async () => {} }) } };
    if (u === player) {
      const isJson = h.Accept === 'application/json';
      return htmlRes(isJson
        ? JSON.stringify({ status: 'success', midias: [{ qualidade: 'SD', url: sd }],
          legendas: [{ label: 'Português', url: pt }, { label: 'English', url: en }, { label: 'Outro', url: 'https://cdn.duplo.example/x.srt' }] })
        : `<script>jwplayer("p").setup({sources:[{"file":"${mp4b}","label":"720p"},{"file":"${mp4}","label":"1080p"}]});</script>`);
    }
    return htmlRes(pages[u]);
  };

  // Lições do TopAnimes aplicadas ao agente: var V, rótulo numérico, código de idioma.
  assert.deepEqual(playerSourcesFromHtml('<script>var V="https://x.example/1080.mp4",T="mp4";</script>'), [['https://x.example/1080.mp4', null]]);
  assert.equal(qualityRank('1080p', 'https://x.example/a.mp4') > qualityRank('720p', 'https://x.example/b.mp4'), true);
  assert.equal(qualityRank('SD', 'https://x.example/sd.m3u8'), 0); // rótulo de HLS sem número não vale
  assert.deepEqual(playerCaptionsFromJson(JSON.stringify({ legendas: [{ label: 'en-US', url: 'https://x.example/e.vtt' }] })), [{ url: 'https://x.example/e.vtt', language: 'en', name: 'en-US' }]);
  assert.equal(topanimesLang('pt-BR'), 'pt');
  assert.deepEqual(playerSourcesFromJson(JSON.stringify({ sources: [{ file: 'https://x.example/1080.mp4', label: '1080p' }] })), [['https://x.example/1080.mp4', '1080p']]);

  const r = await probeSite(site + '/animes/show/', store);
  assert.ok(r.ok, JSON.stringify(r.report));
  assert.equal(r.site.kind, 'players');
  // O mesmo player foi consultado no JSON e no HTML, com o Referer do episódio.
  assert.ok(seen.some(([u, ref, acc]) => u === player && ref === ep1 && acc === 'application/json'));
  assert.ok(seen.some(([u, ref, acc]) => u === player && ref === ep1 && acc === 'text/html'));

  const one = await resolveLink(site + '/animes/show/', ep1, undefined, store);
  assert.equal(one.streamUrl, mp4); // MP4 1080p do HTML vence o HLS SD do JSON e o 720p rotulado
  assert.equal(one.format, undefined);
  assert.equal(one.delivery, 'DELIVERY_SERVE'); // a CDN exige o Referer da página do player
  assert.equal(one.referer, player);
  assert.equal(one.headers.Referer, player);
  assert.equal(one.headers['Sec-Fetch-Dest'], 'video');
  assert.equal(one.headers['Sec-Fetch-Mode'], 'no-cors');
  assert.equal(one.subtitle, pt);
  assert.deepEqual(one.captions, [{ url: pt, language: 'pt', name: 'Português' }, { url: en, language: 'en', name: 'English' }]);
  assert.equal(one.cacheTag, 'pl2');
  const found = await embedStream(ep1, true);
  assert.equal(found.url, mp4);
  assert.equal(found.needsReferer, true);
});

test('agentes: site com protetor (tap_secure_issue) é aprovado e resolve pelo MP4 do player.php', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const store = new SiteStore();
  const site = 'https://protegido.to';
  const LIST = site + '/animes/show/';
  const EP = site + '/episodio/show-episodio-1/';
  const MP4 = 'https://cdn.protegido.to/1080.mp4';
  const HLS = 'https://cdn.protegido.to/sd.m3u8';
  const P1 = site + '/player.php?id=1';
  const P2 = site + '/player.php?id=2';
  const F1 = 'https://zu.protegido.to/?id=x';
  const F2 = 'https://json.protegido.to/?id=y';
  const VTT_PT = 'https://json.protegido.to/pt.vtt';
  const VTT_EN = 'https://json.protegido.to/en.vtt';
  const listHtml = `<html><head><title>Assistir Show Online em PT-BR - PROTEGIDO</title><meta property="og:site_name" content="Protegido"></head><body><ul class='episodios'><li class='mark-1' data-id='1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='${EP}'>Episódio 1</a></div></li></ul></body></html>`;
  const epHtml = `<div class="tap-episode-player"><div class="tap-episode-servers"><button type="button" class="tap-open" data-num="1">Zuplay</button><button type="button" class="tap-open" data-num="2">Vidstreaming</button></div></div>
    <script>(function(){let d=new URLSearchParams({action:"tap_secure_issue",episode:"99",num:selected.dataset.num,nonce:"abc"});fetch("${site}/wp-admin/admin-ajax.php",{method:"POST",body:d});})();</script>`;
  const jsonRes = (obj, status = 200, extraHeaders = {}) => ({
    ok: status >= 200 && status < 300, status, headers: new Headers({ 'content-type': 'application/json', ...extraHeaders }),
    text: async () => JSON.stringify(obj), json: async () => obj,
  });
  const pageRes = (body, status = 200, extraHeaders = {}, location = null) => ({
    ok: status >= 200 && status < 300, status,
    headers: new Headers({ 'content-type': 'text/html', ...(location ? { location } : {}), ...extraHeaders }),
    text: async () => body,
  });
  global.fetch = async (url, opts = {}) => {
    const u = String(url);
    const h = opts.headers ?? {};
    const form = opts.body instanceof URLSearchParams ? opts.body : null;
    if (u === LIST) return pageRes(listHtml);
    if (u === EP) return pageRes(epHtml);
    if (u === site + '/wp-admin/admin-ajax.php') {
      assert.equal(opts.method, 'POST');
      assert.equal(h.Referer, EP);
      assert.equal(h.Origin, site);
      assert.equal(form.get('action'), 'tap_secure_issue');
      assert.equal(form.get('episode'), '99');
      assert.equal(form.get('nonce'), 'abc');
      return jsonRes({ success: true, data: { url: `https://protetor.example/topanimes.php?go=${form.get('num')}` } });
    }
    if (u.startsWith('https://protetor.example/topanimes.php?go=')) {
      const num = u.split('go=')[1];
      return pageRes(`<script>var destination="/bridge.php?u=${encodeURIComponent(`https://espera.example/topanimeshd.php?token=tok${num}`)}";</script>`, 200, { 'set-cookie': `xbr_mp_sid_v1=p${num}; path=/` });
    }
    if (u.startsWith('https://protetor.example/bridge.php?')) {
      const num = /token=tok(\d)/.exec(new URL(u).searchParams.get('u'))[1];
      assert.ok(h.Cookie?.includes(`xbr_mp_sid_v1=p${num}`));
      return pageRes('', 302, {}, `https://espera.example/topanimeshd.php?token=tok${num}`);
    }
    if (u.startsWith('https://espera.example/topanimeshd.php?')) {
      const num = /token=tok(\d)/.exec(u)[1];
      if (u.includes('unlock=1')) {
        assert.equal(h.Accept, 'application/json');
        assert.ok(h.Cookie?.includes(`PHPSESSID=s${num}`));
        return jsonRes({ ok: true, proplayer: num === '1' ? P1 : P2 });
      }
      return pageRes('<title>Preparando player...</title>', 200, { 'set-cookie': `PHPSESSID=s${num}; path=/` });
    }
    if (u === P1) return pageRes(`<iframe src="${F1}"></iframe>`);
    if (u === P2) return pageRes(`<iframe src="${F2}"></iframe>`);
    if (u === F1) return pageRes(`<script>jwplayer("p").setup({sources:[{"file":"${MP4}","type":"video/mp4","label":"1080p"}]});</script>`);
    if (u === F2) {
      assert.equal(h.Referer, P2);
      assert.equal(h.Accept, 'application/json');
      return jsonRes({
        status: 'success',
        midias: [{ qualidade: 'SD', url: HLS }, { qualidade: 'FD', url: 'https://cdn.protegido.to/fd.m3u8' }],
        legendas: [{ label: 'Português', url: VTT_PT }, { label: 'English', url: VTT_EN }],
      });
    }
    if (u === MP4) {
      if (h.Referer === P1 && h['Sec-Fetch-Dest'] === 'video' && h['Sec-Fetch-Mode'] === 'no-cors') return videoRes();
      return { ok: false, status: 403, headers: new Headers({ 'content-type': 'text/plain' }), body: null, text: async () => 'Access Denied' };
    }
    return pageRes('', 404);
  };

  const probe = await probeSite(LIST, store);
  assert.ok(probe.ok, JSON.stringify(probe.report));
  assert.equal(probe.site.kind, 'players');
  assert.ok(probe.report.some((v) => v.agent === 'players' && v.ok));

  const one = await resolveLink(LIST, EP, undefined, store);
  assert.equal(one.streamUrl, MP4);
  assert.equal(one.delivery, 'DELIVERY_SERVE');
  assert.equal(one.referer, P1);
  assert.equal(one.headers.Referer, P1);
  assert.equal(one.headers['Sec-Fetch-Dest'], 'video');
  assert.equal(one.headers['Sec-Fetch-Mode'], 'no-cors');
  assert.deepEqual(one.captions, [
    { url: VTT_PT, language: 'pt', name: 'Português' },
    { url: VTT_EN, language: 'en', name: 'English' },
  ]);
  assert.equal(one.subtitle, VTT_PT);
  assert.equal(one.cacheTag, 'pl2');
});

test('rota /api/sites: avaliar, conferir, remover e listar no estado', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const pages = {
    'https://rota.to/anime/x': '<html><body><a href="https://rota.to/v/ep-1.mp4">Episódio 1</a><a href="https://rota.to/v/ep-2.mp4">Episódio 2</a></body></html>',
  };
  global.fetch = async (url) => String(url).endsWith('.mp4') ? videoRes() : htmlRes(pages[String(url)]);
  const cookie = `senpaicast=${auth.cookie()}`;

  assert.equal((await send('/api/sites/probe', { body: { url: 'não é link' }, cookie })).status, 400);
  const r = await send('/api/sites/probe', { body: { url: 'https://rota.to/anime/x' }, cookie });
  assert.equal(r.status, 200);
  const d = JSON.parse(r.body);
  assert.ok(d.ok && d.site.kind === 'direct');

  const st = JSON.parse((await send('/api/state', { cookie })).body);
  assert.ok(st.sites.some((s) => s.host === 'rota.to' && !s.builtin && s.ok));
  assert.ok(st.sites.some((s) => s.host === 'animefire.one' && s.builtin));

  // O link avaliado já passa pela fila de escolha como os nativos.
  const cast = await send('/api/cast', { body: { url: 'https://rota.to/anime/x' }, cookie });
  assert.equal(JSON.parse(cast.body).choose.episodes.length, 2);

  assert.ok(JSON.parse((await send('/api/sites/check', { body: { host: 'rota.to' }, cookie })).body).ok);
  assert.equal((await send('/api/sites/check', { body: { host: 'nao.existe' }, cookie })).status, 400);
  assert.equal((await send('/api/sites/remove', { body: { host: 'rota.to' }, cookie })).status, 200);
  const st2 = JSON.parse((await send('/api/state', { cookie })).body);
  assert.ok(!st2.sites.some((s) => s.host === 'rota.to'));
});

test('idiomas: detectLangs lê lang/og:locale e palavras típicas', () => {
  assert.deepEqual(detectLangs('<html lang="pt-BR"><body>Assistir online</body></html>'), ['pt-BR']);
  assert.deepEqual(detectLangs('<html lang="en-US"><head><meta property="og:locale" content="en_US"></head><body>Episode 1 English Subbed</body></html>'), ['en']);
  assert.deepEqual(detectLangs('<html><body>Animes legendados e dublados</body></html>'), ['pt-BR']);
  assert.deepEqual(detectLangs('<html lang="pt-BR"><body>legendado e subbed</body></html>'), ['pt-BR', 'en']);
  assert.deepEqual(detectLangs('<html><body>nada aqui</body></html>'), []);
});

test('Dailymotion: acha o id em iframe lazy/script/csg, config URL e converte SRT em WebVTT', () => {
  const html = `<iframe src="about:blank" data-litespeed-src="https://geo.dailymotion.com/player/x1.html?video=AbC123"></iframe>
    <script src="https://geo.dailymotion.com/player/xd.js" data-video="XyZ789"></script>
    <iframe src="https://www.dailymotion.com/embed/video/Emb456"></iframe>`;
  assert.deepEqual(dailymotionIds(html), ['AbC123', 'Emb456', 'XyZ789']);
  const csg = Buffer.from('<iframe src="https://geo.dailymotion.com/player/y.html?video=Csg123"></iframe>').toString('base64');
  assert.deepEqual(dailymotionIds(`<iframe data-csg="${csg}"></iframe>`), ['Csg123']);
  assert.deepEqual(iframeSrcs(html, 'https://site.example/'), ['https://geo.dailymotion.com/player/x1.html?video=AbC123', 'https://www.dailymotion.com/embed/video/Emb456']);
  assert.deepEqual(dailymotionConfigUrls('<iframe data-player-config-url="/api/player-config?episode_id=821&amp;server_id=4791"></iframe>', 'https://site.example/watch/x'), ['https://site.example/api/player-config?episode_id=821&server_id=4791']);
  assert.equal(srtToVtt('\uFEFF1\r\n00:00:00,000 --> 00:00:06,200\r\nOlá\r\n'), 'WEBVTT\n\n1\n00:00:00.000 --> 00:00:06.200\nOlá\n');
  assert.equal(srtToVtt('1\n00:00:01,500 --> 00:00:02,000\nx'), 'WEBVTT\n\n1\n00:00:01.500 --> 00:00:02.000\nx\n');
});

test('catálogo: sites pré-aprovados entram na loja e removidos não ressuscitam', () => {
  const file = path.join(dir, 'sites-seed.json');
  const s1 = new SiteStore(file);
  const gogo = s1.forHost('gogoanime.by');
  assert.ok(gogo && gogo.kind === 'players' && gogo.langs.includes('en'));
  assert.ok(s1.publicList().some((s) => s.host === 'gogoanime.by' && !s.builtin));
  s1.remove('gogoanime.by');
  const s2 = new SiteStore(file);
  assert.equal(s2.forHost('gogoanime.by'), null);
  assert.ok(s2.publicList().some((s) => s.host === 'animesdigital.org' && s.builtin && s.langs.includes('pt-BR')));
});

test('página /browse lista os sites suportados para o navegador embutido', async () => {
  const r = await send('/browse');
  assert.equal(r.status, 200);
  assert.match(r.body, /<h1>Navegar nos sites<\/h1>/);
  assert.match(r.body, /href="https:\/\/meusanimes\.blog\/"/);
  assert.match(r.body, /Meus Animes/);
});

test('agentes: episódio no slug (-episode-N), player data-src e base64 no iframe', () => {
  assert.ok(isEpisodeLikeUrl('https://gogo.example/show-episode-12-english-subbed/'));
  assert.ok(!isEpisodeLikeUrl('https://gogo.example/category/show/'));
  const list = `<html><body>
    <a href="/show-episode-2-english-subbed/">Show Episode 2</a>
    <a href="/show-episode-1-english-subbed/">Show Episode 1</a>
    <a href="/show-episode-1-english-subbed/feed/">feed</a>
    <a href="/category/show/">categoria</a>
    <div id="sidebar"><a href="/outra-serie-episode-9-english-subbed/">Outra Série Episode 9</a></div></body></html>`;
  assert.deepEqual(parseDooPlayEpisodes(list, 'https://gogo.example').map((e) => e.number), [1, 2]); // sidebar fica de fora
  const b64 = Buffer.from('https://blog.example/2026/10/post.html').toString('base64');
  const frames = iframeSrcs(`<iframe src="https://site.example/${b64}/12/bg.mp4?p=2"></iframe><li class="player-type-link" data-src="https://site.example/player/?source=blogger&amp;url=abc"><span>SD</span></li>`, 'https://site.example/video/a/1/');
  assert.deepEqual(frames, ['https://blog.example/2026/10/post.html', 'https://site.example/player/?source=blogger&url=abc']);
  const gv = 'https://rr4.googlevideo.com/videoplayback?expire=1&itag=22&id=x';
  assert.deepEqual(mediaUrlsFromHtml(`<script>var fileUrl = "${gv}";</script>`), [gv]);
});

test('agentes: site com episódio no slug e player data-src (Gogoanime) cadastra sozinho', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const store = new SiteStore();
  const site = 'https://gogo.example';
  const ep1 = site + '/show-episode-1-english-subbed/';
  const player = site + '/player/?source=blogger&url=abc';
  const gv18 = 'https://rr1.googlevideo.com/videoplayback?itag=18&id=x';
  const gv22 = 'https://rr2.googlevideo.com/videoplayback?itag=22&id=x';
  const pages = {
    [site + '/category/show/']: `<html lang="en-US"><head><meta property="og:site_name" content="Gogoanime"><meta property="og:title" content="Show Archives - Gogoanime"><title>Show Archives - Gogoanime</title></head><body>
      <a href="${ep1}">Show Episode 1 English Subbed</a><a href="${site}/show-episode-2-english-subbed/">Show Episode 2 English Subbed</a></body></html>`,
    [ep1]: `<html lang="en-US"><body><ul class="player-options"><li class="player-type-link" data-src="${player.replace(/&/g, '&amp;')}"><span>SD</span></li></ul></body></html>`,
    [player]: `<html><script>var fileUrl = "${gv18}"; var other = "${gv22}";</script></html>`,
  };
  global.fetch = async (url) => String(url).includes('googlevideo.com') ? videoRes() : htmlRes(pages[String(url)]);

  const r = await probeSite(site + '/category/show/', store);
  assert.ok(r.ok, JSON.stringify(r.report));
  assert.equal(r.site.kind, 'players');
  assert.equal(r.site.episodes, 2);
  assert.deepEqual(r.site.langs, ['en']);
  const choose = await resolveLink(site + '/category/show/', undefined, undefined, store);
  assert.equal(choose.choose.title, 'Show'); // sem "Archives" nem o nome do site
  assert.equal(choose.choose.episodes.length, 2);
  const one = await resolveLink(site + '/category/show/', ep1, undefined, store);
  assert.equal(one.streamUrl, gv22); // melhor itag (720p) primeiro
  assert.equal(one.delivery, 'DELIVERY_SERVE'); // googlevideo é preso ao IP
});

test('meus animes: temporadas + player meusdoramas (get-video.php → Blogger) aprova e resolve', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const store = new SiteStore();
  const site = 'https://meusanimes.blog';
  const animPage = site + '/a/show/';
  const ep11 = site + '/e/show-1-episodio-1/';
  const ep12 = site + '/e/show-1-episodio-2/';
  const ep21 = site + '/e/show-2-episodio-1/';
  const serv = 'https://serv01.meusdoramas.club';
  const gv18 = 'https://rr1.googlevideo.com/videoplayback?itag=18&id=x';
  const gv22 = 'https://rr2.googlevideo.com/videoplayback?itag=22&id=x';
  const mp4 = 'https://cdn.meus.example/720.mp4';
  const vg = 'https://www.blogger.com/video.g?token=abc';
  const esc = (u) => u.replace(/&/g, '\\u0026').replace(/=/g, '\\u003d');
  const pages = {
    [animPage]: `<html lang="pt-BR"><head><title>Assistir Show Todos os Episodios Online - Meus Animes</title></head><body>
      <div class='se-c'><div class='se-q'><span class='se-t se-o'>1</span><span class='title'>Temporada 1</span></div>
        <ul class='episodios'>
          <li class='mark-1'><div class='numerando'>1 - 1</div><div class='episodiotitle'><a href='${ep11}'>Episódio 1</a></div></li>
          <li class='mark-2'><div class='numerando'>1 - 2</div><div class='episodiotitle'><a href='${ep12}'>Episódio 2</a></div></li>
        </ul></div>
      <div class='se-c'><div class='se-q'><span class='se-t'>2</span><span class='title'>Temporada 2</span></div>
        <ul class='episodios'>
          <li class='mark-1'><div class='numerando'>2 - 1</div><div class='episodiotitle'><a href='${ep21}'>Episódio 1</a></div></li>
        </ul></div></body></html>`,
    [ep11]: `<html><body><div id='option-2'><iframe src='${serv}/#/video/62255/1/1/'></iframe></div></body></html>`,
    [ep12]: `<html><body><div id='option-2'><iframe src='${serv}/#/video/62255/1/2/'></iframe></div></body></html>`,
    [ep21]: `<html><body><div id='option-2'><iframe src='${serv}/#/video/62255/2/1/'></iframe></div></body></html>`,
    [`${serv}/posts/get-video.php?episode_number=1&season_number=1&tmdb=62255`]: JSON.stringify({ success: true, videoUrl: vg }),
    [`${serv}/posts/get-video.php?episode_number=2&season_number=1&tmdb=62255`]: JSON.stringify({ success: true, videoUrl: [{ label: '720p', file: mp4 }] }),
    [`${serv}/posts/get-video.php?episode_number=1&season_number=2&tmdb=62255`]: JSON.stringify({ success: true, videoUrl: vg }),
    [vg]: `<c-wiz data-p="&quot;${esc(gv18)}&quot;,&quot;${esc(gv22)}&quot;"></c-wiz>`,
  };
  const seen = [];
  global.fetch = async (url, opts = {}) => {
    const u = String(url), h = opts.headers ?? {};
    seen.push([u, h.Referer ?? null, h.Accept ?? null]);
    if (u === gv22 || u === gv18 || u === mp4) return videoRes();
    return htmlRes(pages[u]);
  };

  // Temporadas: mesma numeração repetida em blocos diferentes não se mistura.
  assert.deepEqual(parseDooPlayEpisodes(pages[animPage], site).map((e) => `${e.season}x${e.number}`), ['1x1', '1x2', '2x1']);
  assert.deepEqual(meusPlayerVideo(`${serv}/#/video/62255/2/1/`), { origin: serv, tmdb: '62255', season: '2', episode: '1' });
  assert.equal(meusPlayerVideo('https://outro.example/embed/1'), null);

  const r = await probeSite(animPage, store);
  assert.ok(r.ok, JSON.stringify(r.report));
  assert.equal(r.site.kind, 'players');
  assert.equal(r.site.episodes, 3);
  assert.deepEqual(r.site.langs, ['pt-BR']);
  // A API do player recebeu o Referer do iframe e Accept JSON, sem abrir o SPA.
  assert.ok(seen.some(([u, ref, acc]) => u === `${serv}/posts/get-video.php?episode_number=1&season_number=1&tmdb=62255` && ref === `${serv}/#/video/62255/1/1/` && acc === 'application/json'));
  assert.ok(!seen.some(([u]) => u === `${serv}/#/video/62255/1/1/`));

  const choose = await resolveLink(animPage, undefined, undefined, store);
  assert.equal(choose.choose.title, 'Show'); // "Todos os Episodios Online - Meus Animes" fica de fora
  assert.deepEqual(choose.choose.episodes.map((e) => `${e.season}x${e.number}`), ['1x1', '1x2', '2x1']);
  const one = await resolveLink(animPage, ep11, undefined, store);
  assert.equal(one.streamUrl, gv22); // melhor itag do Blogger (720p)
  assert.equal(one.delivery, 'DELIVERY_SERVE'); // googlevideo é preso ao IP
  const two = await resolveLink(animPage, ep12, undefined, store);
  assert.equal(two.streamUrl, mp4); // lista de arquivos rotulados do player também vale
});

test('agentes: lista de episódios paginada junta as páginas da mesma categoria', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const site = 'https://pag.example';
  const pages = {
    [site + '/category/show/']: `<html lang="en"><head><meta property="og:site_name" content="Pag"></head><body><a href="${site}/show-episode-2-english-subbed/">Ep 2</a><a href="${site}/category/show/page/2/">2</a><div id="sidebar"><a href="${site}/other-episode-1-english-subbed/">Other</a></div></body></html>`,
    [site + '/category/show/page/2/']: `<html><body><a href="${site}/show-episode-1-english-subbed/">Ep 1</a></body></html>`,
  };
  global.fetch = async (url) => htmlRes(pages[String(url)]);
  const store = new SiteStore();
  store.upsert('pag.example', 'Pag', 'players', site, site + '/category/show/', 2, ['en']);
  const choose = await resolveLink(site + '/category/show/', undefined, undefined, store);
  assert.deepEqual(choose.choose.episodes.map((e) => e.number), [1, 2]);
});

test('agentes: players testa outros episódios quando o 1º está fora do ar', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const site = 'https://velho.example';
  const ep1 = site + '/show-episode-1-english-subbed/';
  const ep2 = site + '/show-episode-2-english-subbed/';
  const gv = 'https://rr1.googlevideo.com/videoplayback?itag=18&id=x';
  const pages = {
    [site + '/category/show/']: `<html lang="en"><head><meta property="og:site_name" content="Velho"></head><body><a href="${ep1}">Episode 1</a><a href="${ep2}">Episode 2</a></body></html>`,
    [ep1]: `<li class="player-type-link" data-src="${site}/player?e=1">SD</li>`,
    [ep2]: `<li class="player-type-link" data-src="${site}/player?e=2">SD</li>`,
    [site + '/player?e=1']: '<html><title>JW Player</title>sem vídeo</html>', // episódio antigo fora do ar
    [site + '/player?e=2']: `<script>var fileUrl = "${gv}";</script>`,
  };
  global.fetch = async (url) => String(url).includes('googlevideo.com') ? videoRes() : htmlRes(pages[String(url)]);
  const r = await probeSite(site + '/category/show/', new SiteStore());
  assert.ok(r.ok, JSON.stringify(r.report));
  assert.equal(r.site.episodes, 2);
});

test('AnimesDigital: lista item_ep e vídeo do Blogger escondido em base64', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  const anime = 'https://animesdigital.org/anime/a/22555222255001';
  const ep = 'https://animesdigital.org/video/a/140241/';
  const blog = 'https://bulborn.blogspot.com/2026/10/black-c-2.html';
  const b64 = Buffer.from(blog).toString('base64');
  const token = 'https://www.blogger.com/video.g?token=abc';
  const pages = {
    [anime]: `<html lang="pt-BR"><head><meta property="og:title" content="Black Clover 2 Todos Episódios Online"></head><body>
      <div class="item_ep b_flex"><a href="${ep}" class="b_flex"><div class="title_anime">Black Clover 2 Episódio 13</div></a></div>
      <div class="item_ep b_flex"><a href="https://animesdigital.org/video/a/140135/" class="b_flex"><div class="title_anime">Black Clover 2 Episódio 12</div></a></div></body></html>`,
    [ep]: `<html><body><iframe src="https://api.anivideo.net/cdn/v1.abc"></iframe><iframe src="https://animesdigital.org/${b64}/12/bg.mp4?p=2"></iframe></body></html>`,
    [blog]: `<html><iframe src="${token}"></iframe></html>`,
    [token]: 'var urls = ["https://redirector.googlevideo.com/videoplayback?id=x\\u0026itag=22\\u0026source=blogger"];',
  };
  global.fetch = async (url) => String(url).startsWith('https://redirector.googlevideo.com/') ? videoRes() : htmlRes(pages[String(url)]);

  assert.equal(animesdigitalKind(anime), 'anime');
  assert.equal(animesdigitalKind(ep), 'episode');
  assert.equal(animesdigitalKind('https://animesdigital.org/'), null);
  assert.equal(animesdigitalKind('https://evil.com/anime/a/1'), null);
  assert.deepEqual(animesdigitalParseEpisodes(pages[anime], 'https://animesdigital.org').map((e) => e.number), [12, 13]);

  const choose = await resolveLink(anime, undefined, undefined, null);
  assert.equal(choose.choose.title, 'Black Clover 2');
  assert.equal(choose.choose.episodes.length, 2);
  const one = await resolveLink(anime, ep, undefined, null);
  assert.ok(one.streamUrl.startsWith('https://redirector.googlevideo.com/'));
  assert.equal(one.delivery, 'DELIVERY_SERVE');
  assert.equal((await resolveLink(ep, undefined, undefined, null)).delivery, 'DELIVERY_SERVE');
  await assert.rejects(resolveLink(anime, 'https://evil.com/x', undefined, null), /Episódio inválido/);
  await assert.rejects(resolveLink('https://animesdigital.org/', undefined, undefined, null), /No AnimesDigital/);
  // Nativo: os agentes não cadastram de novo.
  const nat = await probeSite(anime, new SiteStore());
  assert.ok(nat.ok && nat.site === null && nat.report[0].agent === 'native');
});

test('link de episódio vira link do anime (guarda a série e mantém a lista à mão)', async (t) => {
  const real = global.fetch;
  t.after(() => { global.fetch = real; });
  assert.equal(await animeLinkFor('https://topanimes.org/episodio/black-clover-2-episodio-13/'), 'https://topanimes.org/animes/black-clover-2/');
  assert.equal(await animeLinkFor('https://animesonlinecc.to/episodio/black-clover-2nd-season-episodio-01'), 'https://animesonlinecc.to/anime/black-clover-2nd-season/');
  assert.equal(await animeLinkFor('https://topanimes.org/animes/black-clover-2/'), null);
  // AnimesDigital: a página do episódio traz o link de volta para o anime.
  const anime = 'https://animesdigital.org/anime/a/22555222255001';
  const ep = 'https://animesdigital.org/video/a/140241/';
  global.fetch = async () => htmlRes(`<a href="${anime}"><i class="material-icons">menu</i></a>`);
  assert.equal(await animeLinkFor(ep), anime);
  // Só troca quando não veio episódio escolhido pela lista; o episódio colado não se perde.
  assert.deepEqual(await canonicalizeLink(ep, undefined, null), { link: anime, episode: ep });
  assert.deepEqual(await canonicalizeLink(anime, ep, null), { link: anime, episode: ep });
  assert.deepEqual(await canonicalizeLink('https://a.com/v.mp4', undefined, null), { link: 'https://a.com/v.mp4', episode: undefined });
});

// ---------- Idiomas ----------
const PAGE_HTML = readFileSync(new URL('./index.html', import.meta.url), 'utf8').replaceAll('\r\n', '\n');
const [, I18N] = /<script id="i18n">([\s\S]*?)<\/script>/.exec(PAGE_HTML);
const i18n = (lang) => new Function('localStorage', 'navigator', 'document', `${I18N}; return { EN, t, tr, lang };`)(
  { getItem: () => lang }, { language: 'en-US' }, { documentElement: {}, body: { querySelectorAll: () => [] } });

test('idiomas: t e tr preenchem, reconhecem o formato e não mexem no português', () => {
  const en = i18n('en'), pt = i18n('pt');
  assert.equal(i18n(null).lang, 'en'); // sem escolha, vale o idioma do aparelho
  assert.equal(en.t('Temporada {}', 2), 'Season 2');
  assert.equal(pt.t('Temporada {}', 2), 'Temporada 2');
  assert.equal(en.tr('O Blogger recusou o pedido (403). Tente de novo.'), 'Blogger refused the request (403). Try again.');
  assert.equal(en.tr('Não deu para passar “Fim $& {}”. Não achei a TV na rede. Ligue a TV e tente de novo.'), 'Could not play “Fim $& {}”. Could not find the TV on the network. Turn it on and try again.');
  assert.equal(pt.tr('Senha incorreta.'), 'Senha incorreta.');
  assert.equal(en.tr('constructor'), 'constructor');
  assert.equal(en.tr(undefined), undefined);
  for (const [k, v] of Object.entries(en.EN)) assert.equal(v.split('{}').length, k.split('{}').length, k);
});

test('idiomas: todo texto da página e dos dois servidores tem tradução', () => {
  const { EN, tr } = i18n('en');
  const missing = [];
  const same = /^(Senpai Cast|http:.*|\d+p|4K|[−+]30 s|Anime4K|Real-ESRGAN)$/;
  const body = PAGE_HTML.slice(PAGE_HTML.indexOf('<body>')).replace(/<script[\s\S]*?<\/script>/g, '');
  const texts = [...body.matchAll(/>([^<]+)</g), ...body.matchAll(/ (?:title|aria-label|placeholder)="([^"]*)"/g)].map((m) => m[1].trim());
  const code = PAGE_HTML.slice(PAGE_HTML.indexOf('</script>', PAGE_HTML.indexOf('id="i18n"')));
  texts.push(...[...code.matchAll(/\bt\('([^']*)'/g)].map((m) => m[1]));
  for (const s of texts) if (s && !same.test(s) && !Object.hasOwn(EN, s)) missing.push(s);
  // Servidores: o que vai dentro de erros, andamento e relatório dos agentes.
  const strings = (src, before, quotes) => [...src.matchAll(new RegExp(`(?:${before})(${quotes})((?:\\\\.|(?!\\1).)+)\\1`, 'g'))].map((m) => m[2].replace(/\$?\{(?:[^{}]|\{[^{}]*\})*\}/g, '7'));
  const node = readFileSync(new URL('./server.mjs', import.meta.url), 'utf8');
  const messages = strings(node, "new (?:Http)?Error\\((?:\\d+, )?|progress\\?\\.\\(|step\\(|act\\.set\\(|return (?=['`][A-ZÀ-Ú][^'`]* )|error: |error = |detail: |[?:] (?=')", "['`]");
  const dir = new URL('./app/Server/', import.meta.url);
  for (const f of readdirSync(dir)) messages.push(...strings(readFileSync(new URL(f, dir), 'utf8'), 'Exception\\(\\$?|HttpErr\\(\\d+, \\$?|Invoke\\(\\$?|Set\\(|Step\\(\\$?|error = |Error = |Detail = \\$?|[?:] (?=")', '"'));
  const portuguese = messages.filter((s) => /[À-ú]|^[A-Z][^ ]* .*[.…]$/.test(s) && !/[\\<]|\{|^7 7;|^(episódios|links de vídeo| · rápido)$/.test(s)); // pedaços de frases montadas: conferidas inteiras abaixo
  assert.ok(portuguese.length > 120, `só ${portuguese.length} mensagens encontradas`);
  portuguese.push('Conferindo o vídeo em 1080p…', 'Conferindo o vídeo…', ...['1 episódio', '3 episódios'].flatMap((n) => [`${n}; o vídeo do 1º abre direto.`, `${n}; o vídeo abre direto (HLS/MP4).`]), '1 link de vídeo; o primeiro abre direto.', '3 links de vídeo; o primeiro abre direto.');
  for (const s of portuguese) if (tr(s) === s) missing.push(s);
  assert.deepEqual([...new Set(missing)], []);
});

test('idiomas: a página inicial do navegador embutido sai em inglês com ?lang=en', async () => {
  const pt = (await send('/browse')).body, en = (await send('/browse?lang=en')).body;
  assert.match(pt, /lang="pt-BR"[\s\S]*Usar este link/);
  assert.match(en, /lang="en"[\s\S]*Browse the sites[\s\S]*Use this link/);
  assert.doesNotMatch(en, /Navegar|Abra um site/);
});
