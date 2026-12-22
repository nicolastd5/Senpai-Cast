import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import { execSync } from 'node:child_process';
import { createHmac, randomBytes, timingSafeEqual } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const PORT = Number(process.env.PORT || 8090);
const HOST = '0.0.0.0';
const CASTOR = process.env.CASTOR_API || 'http://127.0.0.1:8091';
const PAGE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'index.html');
const PASSWORD_FILE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'senha.json');

// ---------- Senha ----------
export class Auth {
  constructor(file) {
    this.file = file;
    this.lock = new Map();
    const saved = fs.existsSync(file) ? JSON.parse(fs.readFileSync(file, 'utf8')) : {};
    this.salt = saved.salt || null;
    this.hash = saved.hash || null;
    this.secret = saved.secret || randomBytes(32).toString('hex');
    this.save();
  }
  save() { fs.writeFileSync(this.file, JSON.stringify({ salt: this.salt, hash: this.hash, secret: this.secret }, null, 2)); }
  get configured() { return Boolean(this.hash); }
  digest(password) { return createHmac('sha256', this.salt).update(password).digest('hex'); }
  cookie() { return createHmac('sha256', this.secret).update('midiatv-v1').digest('hex'); }
  create(password) {
    if (this.configured) throw Object.assign(new Error('A senha já foi criada.'), { status: 409 });
    if (!/^\d{4}$/.test(password)) throw Object.assign(new Error('A senha precisa ter exatamente 4 números.'), { status: 400 });
    this.salt = randomBytes(16).toString('hex');
    this.hash = this.digest(password);
    this.save();
  }
  login(req, password) {
    const ip = req.socket.remoteAddress || '?';
    const now = Date.now();
    const lock = this.lock.get(ip) || { fails: 0, until: 0 };
    if (lock.until > now) throw Object.assign(new Error('Muitas tentativas. Espere um minuto.'), { status: 429 });
    if (!this.configured || this.digest(password) !== this.hash) {
      lock.fails += 1;
      if (lock.fails >= 5) { lock.until = now + 60_000; lock.fails = 0; }
      this.lock.set(ip, lock);
      throw Object.assign(new Error('Senha incorreta.'), { status: 401 });
    }
    this.lock.delete(ip);
  }
  valid(req) {
    const cookie = /(?:^|;\s*)midiatv=([a-f0-9]{64})(?:;|$)/.exec(req.headers.cookie || '')?.[1];
    if (!cookie) return false;
    return timingSafeEqual(Buffer.from(cookie), Buffer.from(this.cookie()));
  }
  loginCookie() { return `midiatv=${this.cookie()}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000`; }
}

// ---------- Castor ----------
// Atualiza o estado do cast a partir de um evento do Watch.
export function applyUpdate(cast, event) {
  const status = event.status;
  if (status) {
    const phase = Object.keys(status)[0];
    if (phase) cast.phase = phase;
    const body = status[phase] ?? {};
    if (body.playhead) {
      cast.position = body.playhead.position == null ? null : parseFloat(body.playhead.position);
      cast.duration = body.playhead.duration == null ? null : parseFloat(body.playhead.duration);
    }
    cast.paused = body.paused != null ? Boolean(body.paused) : (cast.paused ?? false);
  }
  if (event.ended) {
    if (event.ended.failed) {
      cast.phase = 'failed';
      cast.error = friendlyError(event.ended.failed);
      console.error('Cast falhou:', event.ended.failed);
    } else {
      cast.phase = 'ended';
    }
  }
}

function friendlyError(failed) {
  const code = failed.code ?? '';
  if (/EXTRACTION/.test(code)) return 'Não consegui extrair o vídeo desta página (proteção ou DRM).';
  if (/DRM/.test(code)) return 'Este vídeo tem DRM e não pode ser reproduzido.';
  return failed.message || 'O Castor não conseguiu tocar este link.';
}

export class Castor {
  constructor(api = CASTOR) { this.api = api; this.device = null; this.cast = null; }
  async request(method, message = {}) {
    const res = await fetch(`${this.api}/castor.v1.${method}`, {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(message),
      signal: AbortSignal.timeout(30_000),
    });
    if (!res.ok) {
      const data = await res.json().catch(() => ({}));
      throw new Error(data.message || data.error || `Castor respondeu ${res.status}`);
    }
    return res;
  }
  async call(method, message = {}) { return (await this.request(method, message)).json(); }
  async findTv() {
    const { devices = [] } = await this.call('DeviceService/List', {});
    const tv = devices.find((d) => d.type === 'DEVICE_TYPE_DLNA' || d.type === 'DEVICE_TYPE_CHROMECAST');
    this.device = tv ? { id: tv.id, name: tv.name, type: tv.type } : null;
    return this.device;
  }
  async start(url, streamUrl, { delivery } = {}) {
    const tv = await this.findTv();
    if (!tv) throw new Error('Não achei a TV na rede. Ligue a TV e tente de novo.');
    const lang = { languages: ['pt', 'por'] };
    const preferences = { audio: lang, subtitles: { preferences: lang } };
    if (delivery) preferences.delivery = delivery;
    const { castId } = await this.call('CastService/Cast', {
      target: { deviceId: tv.id },
      source: streamUrl ? { stream: { url: streamUrl } } : sourceFor(url),
      preferences,
    });
    this.cast = { id: castId, url, device: tv.name, phase: 'connecting', position: null, duration: null, volume: 1, muted: false, paused: false };
    this.watch(this.cast).catch(() => {});
  }
  // O Watch é um stream Connect: cada mensagem vem num envelope de 5 bytes
  // (1 de flags + 4 de tamanho) seguido do JSON. Flags com bit 2 = fim.
  async watch(cast) {
    const res = await this.request('CastService/Watch', { castId: cast.id });
    if (!res?.body) { cast.phase = 'ended'; return; }
    let buf = Buffer.alloc(0);
    for await (const chunk of res.body) {
      buf = Buffer.concat([buf, chunk]);
      for (;;) {
        if (buf.length < 5) break;
        const flag = buf[0];
        const len = buf.readUInt32BE(1);
        if (buf.length < 5 + len) break;
        const payload = buf.subarray(5, 5 + len);
        buf = buf.subarray(5 + len);
        if (flag & 2) continue;
        let event;
        try { event = JSON.parse(payload.toString('utf8')); } catch { continue; }
        applyUpdate(cast, event);
      }
    }
    if (cast.phase !== 'failed') cast.phase = 'ended';
  }
  async control(action, position) {
    const cast = this.cast;
    if (!cast || cast.phase === 'ended') throw new Error('Nada está tocando agora.');
    const method = { pause: 'Pause', resume: 'Resume', stop: 'Stop', seek: 'Seek' }[action];
    const message = { castId: cast.id };
    if (action === 'seek') message.positionSeconds = position;
    await this.call(`CastService/${method}`, message);
    if (action === 'pause') cast.paused = true;
    if (action === 'resume') cast.paused = false;
    if (action === 'stop') cast.phase = 'ended';
    if (action === 'seek') cast.position = position;
  }
}

// Link de arquivo de vídeo vai direto; qualquer outra página passa pelo scraping.
export function sourceFor(url) {
  const { pathname } = new URL(url);
  return /\.(mp4|m4v|mkv|webm|mov|avi|ts|m3u8|mpd)$/i.test(pathname)
    ? { stream: { url } }
    : { pages: { urls: [url] } };
}

// ---------- AnimeFire ----------
// O site é um app sem URL por episódio e o vídeo só começa com um clique, então o
// scraping do Castor não acha nada. A API pública dele entrega o HLS direto.
const BROWSER_UA = 'Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36';

export function animefireAnimeId(url) {
  const u = new URL(url);
  if (!/^(www\.)?animefire\.one$/.test(u.hostname)) return null;
  return /^\/anime\/([A-Za-z0-9_-]+)\/?$/.exec(u.pathname)?.[1] ?? null;
}

async function animefireApi(path) {
  let res;
  try {
    res = await fetch(`https://api.animefire.one${path}?v=3`, {
      headers: {
        Accept: 'application/json',
        'User-Agent': BROWSER_UA,
        Origin: 'https://animefire.one',
        Referer: 'https://animefire.one/',
      },
      signal: AbortSignal.timeout(15_000),
    });
  } catch {
    throw new Error('O AnimeFire não respondeu. Tente de novo.');
  }
  if (res.status === 404) throw new Error('Não achei isso no AnimeFire. Confira o link.');
  if (!res.ok) throw new Error(`O AnimeFire recusou o pedido (${res.status}). Tente de novo.`);
  const { data } = await res.json().catch(() => ({}));
  if (!data) throw new Error('O AnimeFire mudou a resposta. O MIDIATV pode precisar de atualização.');
  return data;
}

async function animefireEpisodes(animeId) {
  const data = await animefireApi(`/anime/${animeId}`);
  const title = Object.values(data.hero?.titles ?? {})[0] ?? 'Anime';
  const episodes = (data.episodes ?? []).map(({ id, season, number, title, audio }) => ({ id, season, number, title, audio }));
  if (!episodes.length) throw new Error('Esse anime ainda não tem episódios no AnimeFire.');
  return { title, episodes };
}

async function animefireStream(episodeId) {
  const data = await animefireApi(`/episode/${episodeId}`);
  const stream = (data.streams ?? []).find((s) => !s.is_offline && s.url);
  if (!stream) throw new Error('Este episódio está fora do ar no AnimeFire.');
  if (!stream.url.startsWith('https://')) throw new Error('O AnimeFire devolveu um link de vídeo inválido.');
  return stream.url;
}

// ---------- Sites WordPress + Blogger ----------
// Família de sites (AnimesOnline e parecidos) com URL por episódio e o vídeo num
// iframe do Blogger direto no HTML. O Blogger entrega o MP4 do googlevideo, que é
// preso ao IP de quem buscou: como o Castor roda no mesmo PC, forçamos o relay.
const WP_SITES = [
  { name: 'AnimesOnline', host: /^(www\.)?animesonlinecc\.to$/, origin: 'https://animesonlinecc.to', search: '/search/' },
  { name: 'AnimesOnline.cloud', host: /^(www\.)?animesonline\.cloud$/, origin: 'https://animesonline.cloud', search: '/search/' },
];

export function wpSite(url) {
  const u = new URL(url);
  const site = WP_SITES.find((s) => s.host.test(u.hostname));
  if (!site) return null;
  const anime = /^\/anime\/([a-z0-9-]+)\/?$/i.exec(u.pathname);
  if (anime) return { site, type: 'anime', slug: anime[1] };
  const episode = /^\/episodio\/([a-z0-9-]+)\/?$/i.exec(u.pathname);
  if (episode) return { site, type: 'episode', slug: episode[1] };
  return null;
}

function wpEpisodeUrl(value) {
  const u = parseLink(value);
  return u && wpSite(u)?.type === 'episode' ? u : null;
}

async function fetchHtml(url, { referer, name = 'O site' } = {}) {
  let res;
  try {
    res = await fetch(url, {
      headers: { 'User-Agent': BROWSER_UA, Accept: 'text/html', ...(referer ? { Referer: referer } : {}) },
      signal: AbortSignal.timeout(20_000),
    });
  } catch {
    throw new Error(`${name} não respondeu. Tente de novo.`);
  }
  if (res.status === 404) throw new Error(`${name}: não achei essa página. Confira o link.`);
  if (!res.ok) throw new Error(`${name} recusou o pedido (${res.status}). Tente de novo.`);
  return res.text();
}

// O vídeo do Blogger vira um MP4 do googlevideo. Os links vêm escapados no HTML;
// ficamos com o melhor formato progressivo (itag 22=720p, 18=360p, 37=1080p…).
async function bloggerStream(bloggerUrl, referer) {
  const html = await fetchHtml(bloggerUrl, { referer, name: 'O Blogger' });
  const decoded = html.replace(/&quot;/g, '"').replace(/&amp;/g, '&').replace(/&#39;/g, "'");
  const urls = [...new Set((decoded.match(/https:\/\/[^"]*googlevideo\.com\/videoplayback[^"]*/g) || [])
    .map((u) => u.replace(/\\+$/, '').replace(/\\u003d/g, '=').replace(/\\u0026/g, '&').replace(/\\\//g, '/')))];
  const height = { 18: 360, 22: 720, 37: 1080, 38: 2160, 59: 480, 78: 480 };
  const progressive = urls
    .map((u) => ({ u, itag: +new URL(u).searchParams.get('itag') }))
    .filter((x) => height[x.itag])
    .sort((a, b) => height[b.itag] - height[a.itag] || b.itag - a.itag);
  if (!progressive.length) throw new Error('Não achei um vídeo tocável neste episódio.');
  return progressive[0].u;
}

// Dois layouts de lista: <li> com "numerando"/"episodiotitle" (AnimesOnline) e
// cartões "episode-card" com data-episode-number/title (AnimesOnline.cloud).
export function parseEpisodes(html, origin) {
  const seasons = [...html.matchAll(/<span class=["']se-t se-o["']>\s*(\d+)\s*<\/span>/g)].map((m) => ({ pos: m.index, n: +m[1] }));
  const seasonAt = (pos) => { let s = 1; for (const x of seasons) { if (x.pos <= pos) s = x.n; else break; } return s; };
  const found = [];
  const seen = new Set();
  const add = (pos, url, number, title) => {
    const href = new URL(url, origin).href;
    if (seen.has(href)) return;
    seen.add(href);
    found.push({ pos, url: href, number, title });
  };
  for (const m of html.matchAll(/<div class=["']episode-card["']([^>]*)>/g)) {
    const attrs = m[1];
    const href = /href=["']([^"']*\/episodio\/[^"']+)["']/.exec(html.slice(m.index, m.index + 2000))?.[1];
    if (!href) continue;
    const number = /data-episode-number=["'](\d+)["']/.exec(attrs)?.[1];
    const title = /data-episode-title=["']([^"']*)["']/.exec(attrs)?.[1];
    add(m.index, href, number ? +number : null, title ?? null);
  }
  for (const m of html.matchAll(/<li>([\s\S]*?)<\/li>/g)) {
    const a = /class=["']episodiotitle["']>\s*<a href=["']([^"']+)["'][^>]*>([^<]*)</.exec(m[1]);
    if (!a || !/\/episodio\//.test(a[1])) continue;
    const number = /class=["']numerando["']>\s*Ep\s*-\s*(\d+)/.exec(m[1])?.[1];
    add(m.index, a[1], number ? +number : null, a[2].trim() || null);
  }
  found.sort((a, b) => a.pos - b.pos);
  return found.map((e, i) => {
    const number = e.number ?? +(/-episodio-(\d+)/.exec(e.url)?.[1] ?? i + 1);
    let title = e.title;
    if (title) title = title.replace(/^epis[oó]dio\s+\d+\s*[-–:]?\s*/i, '').trim() || null;
    return { id: e.url, season: seasonAt(e.pos), number, title };
  });
}

async function wpEpisodes(site, animeUrl) {
  const html = await fetchHtml(animeUrl, { name: site.name });
  const raw = (html.match(/<meta property="og:title" content="([^"]*)"/) || [])[1] ?? 'Anime';
  const title = raw.replace(/\s*online\s*$/i, '').trim() || raw;
  const episodes = parseEpisodes(html, new URL(animeUrl).origin);
  if (!episodes.length) throw new Error(`Não achei episódios nesse anime no ${site.name}.`);
  return { title, episodes };
}

async function wpStream(site, epUrl) {
  const html = await fetchHtml(epUrl, { name: site.name });
  const frame = /<iframe[^>]*src=["']([^"']*blogger\.com\/video\.g[^"']*)["']/i.exec(html)?.[1];
  if (!frame) throw new Error(`Não achei o vídeo neste episódio no ${site.name}. Ele pode estar fora do ar.`);
  return bloggerStream(frame, epUrl);
}

// ---------- Infinite Fansub ----------
// Fansub com link direto de download (.mkv no OpenDrive via od.lk) por episódio.
// O Castor toca o arquivo como stream direto e transcodifica o que a TV não lê.
export function ifProject(url) {
  const u = new URL(url);
  if (!/^(www\.)?infinitefansub\.com$/.test(u.hostname)) return null;
  const m = /^\/projeto\/([a-z0-9-]+)(?:\/pagina\/(\d+))?\/?$/i.exec(u.pathname);
  return m ? { slug: m[1], page: m[2] ? +m[2] : 1 } : null;
}

function ifEpisodeUrl(value) {
  const u = parseLink(value);
  return u && /^(www\.)?od\.lk$/.test(new URL(u).hostname) ? u : null;
}

// Cada episódio tem um marcador <span id=epiN> e, dentro do seu bloco, um link
// od.lk. Ficamos com o primeiro link depois de cada marcador (o formato FullHD).
function ifParsePage(html) {
  const markers = [...html.matchAll(/<span id=epi(\d+)><\/span>/g)].map((m) => ({ pos: m.index, n: +m[1] }));
  const links = [...html.matchAll(/href="(https:\/\/od\.lk\/[^"]+)"/g)].map((m) => ({ pos: m.index, url: m[1] }));
  const eps = [];
  for (let i = 0; i < markers.length; i++) {
    const end = i + 1 < markers.length ? markers[i + 1].pos : Infinity;
    const link = links.find((l) => l.pos > markers[i].pos && l.pos < end);
    if (link) eps.push({ number: markers[i].n, url: link.url });
  }
  return eps;
}

async function ifEpisodes(projectUrl) {
  const { slug, page } = ifProject(projectUrl);
  const first = await fetchHtml(projectUrl, { name: 'O Infinite Fansub' });
  const title = (first.match(/property=og:title content="([^"]*)"/) || [])[1] ?? 'Anime';
  const byNumber = new Map();
  const add = (html) => { for (const e of ifParsePage(html)) if (!byNumber.has(e.number)) byNumber.set(e.number, e); };
  add(first);
  const pages = [...new Set([...first.matchAll(/\/projeto\/[a-z0-9-]+\/pagina\/(\d+)/gi)].map((m) => +m[1]))]
    .sort((a, b) => a - b).filter((p) => p !== page).slice(0, 25);
  for (const p of pages) add(await fetchHtml(`https://infinitefansub.com/projeto/${slug}/pagina/${p}`, { name: 'O Infinite Fansub' }));
  const episodes = [...byNumber.values()].sort((a, b) => a.number - b.number)
    .map((e) => ({ id: e.url, season: 1, number: e.number, title: null }));
  if (!episodes.length) throw new Error('Não achei episódios com link direto nesse projeto.');
  return { title, episodes };
}

// ---------- Busca ----------
// Pesquisa o nome nos sites suportados e devolve títulos com link e capa. Cada
// site que falha só some da lista; a busca não trava por causa de um deles.
async function animefireSearch(q) {
  const list = await animefireApi(`/animes/pesquisar?q=${encodeURIComponent(q)}`);
  return (Array.isArray(list) ? list : []).map((a) => ({
    title: Object.values(a.titles ?? {})[0] ?? 'Anime',
    url: `https://animefire.one/anime/${a.id}`,
    poster: a.poster_srcset?.split(',')[0]?.trim().split(/\s+/)[0] ?? a.poster_src,
    site: 'AnimeFire',
  }));
}

// Resultados do WordPress: um <a href="/anime/…"> envolvendo um <img alt="Título">.
export function wpSearchParse(html, origin) {
  const out = [];
  const seen = new Set();
  for (const m of html.matchAll(/<a href=["']([^"']*\/anime\/[^"']+)["'][^>]*>\s*<img([^>]*)>/g)) {
    const url = new URL(m[1], origin).href;
    if (!/\/anime\/[a-z0-9-]+\/?$/i.test(new URL(url).pathname) || seen.has(url)) continue;
    seen.add(url);
    const title = /alt=["']([^"']*)["']/.exec(m[2])?.[1]?.trim();
    const poster = /\ssrc=["']([^"']+)["']/.exec(m[2])?.[1];
    if (title) out.push({ title, url, poster });
  }
  return out;
}

async function wpSearch(site, q) {
  const html = await fetchHtml(`${site.origin}${site.search}${encodeURIComponent(q)}`, { name: site.name });
  return wpSearchParse(html, site.origin).map((r) => ({ ...r, site: site.name }));
}

export function ifSlug(s) {
  return s.trim().toLowerCase().normalize('NFD').replace(/[̀-ͯ]/g, '')
    .replace(/\s+/g, '-').replace(/[^\w-]+/g, '').replace(/--+/g, '-').replace(/^-+|-+$/g, '');
}

async function ifSearch(q) {
  const slug = ifSlug(q);
  if (!slug) return [];
  const html = await fetchHtml(`https://infinitefansub.com/pesquisa/${encodeURIComponent(slug)}`, { name: 'O Infinite Fansub' });
  const out = [];
  for (const m of html.matchAll(/<div class=["']?anime["']?([^>]*)>[\s\S]*?<span class=["']?anim-name["']?>([^<]*)<\/span>/g)) {
    const path = /window\.location\.href=['"]([^"']+)['"]/.exec(m[1])?.[1];
    if (!path || !/\/projeto\//.test(path)) continue;
    const poster = /data-async-bgimg=["']([^"']+)["']/.exec(m[1])?.[1];
    out.push({
      title: m[2].trim(),
      url: new URL(path, 'https://infinitefansub.com').href,
      poster: poster ? new URL(poster, 'https://infinitefansub.com').href : undefined,
      site: 'Infinite Fansub',
    });
  }
  return out;
}

export async function searchAll(q) {
  const lists = await Promise.all([
    animefireSearch(q).catch(() => []),
    ...WP_SITES.map((s) => wpSearch(s, q).catch(() => [])),
    ifSearch(q).catch(() => []),
  ]);
  return lists.flatMap((list) => list.slice(0, 6)).slice(0, 24);
}

// ---------- HTTP ----------
export function parseLink(value) {
  if (typeof value !== 'string') return null;
  try {
    const url = new URL(value.trim());
    return ['http:', 'https:'].includes(url.protocol) ? url.href : null;
  } catch { return null; }
}

function readJson(req, limit = 20_000) {
  return new Promise((resolve, reject) => {
    let size = 0;
    const chunks = [];
    req.on('data', (chunk) => {
      size += chunk.length;
      if (size > limit) { reject(new HttpError(413, 'Pedido grande demais.')); req.destroy(); return; }
      chunks.push(chunk);
    });
    req.on('end', () => {
      try { resolve(JSON.parse(Buffer.concat(chunks).toString('utf8') || '{}')); }
      catch { reject(new HttpError(400, 'JSON inválido.')); }
    });
    req.on('error', reject);
  });
}

class HttpError extends Error {
  constructor(status, message) { super(message); this.status = status; }
}

function hostOf(req) {
  const raw = req.headers.host ?? '';
  return raw.startsWith('[') ? raw.slice(0, raw.indexOf(']') + 1) : raw.split(':')[0];
}
function localHostnames() {
  const names = new Set(['localhost', '127.0.0.1', '::1', '[::1]']);
  for (const list of Object.values(os.networkInterfaces())) for (const i of list ?? []) names.add(i.address);
  return names;
}
function isLocalSocket(req) {
  return ['127.0.0.1', '::1', '::ffff:127.0.0.1'].includes(req.socket.remoteAddress ?? '');
}

export function createApp({ castor, auth, page }) {
  const handler = async (req, res) => {
    const url = (req.url ?? '/').split('?')[0];
    const send = (code, body, type = 'application/json; charset=utf-8') => {
      res.writeHead(code, { 'Content-Type': type, 'Cache-Control': 'no-store' });
      res.end(body);
    };
    if (req.method === 'GET' && (url === '/' || url === '/index.html')) {
      res.setHeader('Content-Security-Policy', "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: https:; frame-ancestors 'none'");
      return send(200, page(), 'text/html; charset=utf-8');
    }
    if (url === '/favicon.ico') return send(204, '');
    try {
      if (url.startsWith('/api/')) {
        const host = hostOf(req);
        if (!localHostnames().has(host)) throw new HttpError(403, 'Endereço não autorizado.');
        const origin = req.headers.origin;
        if (origin && new URL(origin).hostname !== host) throw new HttpError(403, 'Origem não autorizada.');
      }
      if (req.method === 'GET' && url === '/api/state') {
        if (!auth.configured) return send(200, JSON.stringify({ setup: isLocalSocket(req) ? 'here' : 'on-pc' }));
        if (!auth.valid(req)) return send(200, JSON.stringify({ login: true }));
        return send(200, JSON.stringify({ tv: castor.device?.name ?? null, cast: castor.cast }));
      }
      if (req.method !== 'POST') throw new HttpError(404, 'Não encontrado.');
      if (!/^application\/json/.test(req.headers['content-type'] ?? '')) throw new HttpError(415, 'Envie JSON.');
      const body = await readJson(req);
      if (url === '/api/setup' || url === '/api/login') {
        const password = typeof body.password === 'string' ? body.password : '';
        if (url === '/api/setup') {
          if (!isLocalSocket(req)) throw new HttpError(403, 'Crie a senha pelo PC.');
          auth.create(password);
        } else auth.login(req, password);
        res.setHeader('Set-Cookie', auth.loginCookie());
        return send(200, JSON.stringify({ ok: true }));
      }
      if (!auth.valid(req)) throw new HttpError(401, 'Entre com a senha.');
      if (url === '/api/search') {
        const q = typeof body.q === 'string' ? body.q.trim().slice(0, 100) : '';
        if (!q) throw new HttpError(400, 'Digite um nome para buscar.');
        return send(200, JSON.stringify({ results: await searchAll(q) }));
      }
      const action = /^\/api\/(cast|pause|resume|stop|seek)$/.exec(url)?.[1];
      if (!action) throw new HttpError(404, 'Não encontrado.');
      if (action === 'cast') {
        const link = parseLink(body.url);
        if (!link) throw new HttpError(400, 'Cole um link completo, começando com http:// ou https://');
        const animeId = animefireAnimeId(link);
        const wp = wpSite(link);
        const ifp = ifProject(link);
        if (animeId) {
          if (body.episode === undefined) return send(200, JSON.stringify({ choose: await animefireEpisodes(animeId) }));
          if (typeof body.episode !== 'string' || !/^[A-Za-z0-9_-]{1,64}$/.test(body.episode)) throw new HttpError(400, 'Episódio inválido.');
          await castor.start(link, await animefireStream(body.episode));
        } else if (wp?.type === 'anime') {
          if (body.episode === undefined) return send(200, JSON.stringify({ choose: await wpEpisodes(wp.site, link) }));
          const epUrl = wpEpisodeUrl(body.episode);
          if (!epUrl) throw new HttpError(400, 'Episódio inválido.');
          await castor.start(link, await wpStream(wp.site, epUrl), { delivery: 'DELIVERY_SERVE' });
        } else if (wp?.type === 'episode') {
          await castor.start(link, await wpStream(wp.site, link), { delivery: 'DELIVERY_SERVE' });
        } else if (ifp) {
          if (body.episode === undefined) return send(200, JSON.stringify({ choose: await ifEpisodes(link) }));
          const odUrl = ifEpisodeUrl(body.episode);
          if (!odUrl) throw new HttpError(400, 'Episódio inválido.');
          await castor.start(link, odUrl);
        } else {
          const host = new URL(link).hostname;
          if (/^(www\.)?animefire\.one$/.test(host)) throw new HttpError(400, 'No AnimeFire, cole o link de um anime (a página com a lista de episódios).');
          if (WP_SITES.some((s) => s.host.test(host))) throw new HttpError(400, 'Cole o link de um anime ou de um episódio desse site.');
          if (/^(www\.)?infinitefansub\.com$/.test(host)) throw new HttpError(400, 'No Infinite Fansub, cole o link de um projeto (a página com os episódios).');
          await castor.start(link);
        }
      } else if (action === 'seek') {
        const position = Number(body.position);
        if (!Number.isFinite(position) || position < 0) throw new HttpError(400, 'Posição inválida.');
        await castor.control('seek', position);
      } else {
        await castor.control(action);
      }
      send(200, JSON.stringify({ ok: true }));
    } catch (error) {
      const status = error.status ?? (error.name === 'TimeoutError' || /fetch failed/.test(error.message) ? 502 : 400);
      const message = status === 502 ? 'O Castor não respondeu. Ele está aberto?' : error.message;
      if (status >= 500) console.error(error);
      send(status, JSON.stringify({ error: message }));
    }
  };
  return http.createServer(handler);
}

// ---------- Inicialização ----------
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const auth = new Auth(PASSWORD_FILE);
  const castor = new Castor();
  const server = createApp({ castor, auth, page: () => fs.readFileSync(PAGE, 'utf8') });
  server.on('error', (error) => {
    console.error(error.code === 'EADDRINUSE' ? `A porta ${PORT} já está em uso. O MIDIATV já deve estar aberto.` : error);
    process.exit(1);
  });
  server.listen(PORT, HOST, () => {
    console.log(`MIDIATV no ar: http://localhost:${PORT}`);
    console.log('No celular, use o endereço que o Castor mostra na rede (porta ' + PORT + ').');
  });
  const refresh = () => castor.findTv().catch(() => {});
  refresh();
  setInterval(refresh, 15_000).unref();

  // Algo externo já apagou o server.mjs mais de uma vez. Se sumir de novo com o
  // servidor no ar, restaura do git na hora pra não quebrar a próxima inicialização.
  const self = fileURLToPath(import.meta.url);
  fs.watch(path.dirname(self), (event, file) => {
    if (file !== 'server.mjs' || fs.existsSync(self)) return;
    try {
      execSync('git restore -- server.mjs', { cwd: path.dirname(self) });
      console.log('[MIDIATV] server.mjs tinha sumido; restaurado do git.');
    } catch (error) {
      console.error('[MIDIATV] Não consegui restaurar o server.mjs:', error.message);
    }
  });
}
