import dgram from 'node:dgram';
import { once } from 'node:events';
import fs from 'node:fs';
import http from 'node:http';
import os from 'node:os';
import { execSync, spawn } from 'node:child_process';
import { createHash, createHmac, randomBytes, timingSafeEqual } from 'node:crypto';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const PORT = Number(process.env.PORT || 8090);
const HOST = '0.0.0.0';
const CASTOR = process.env.CASTOR_API || 'http://127.0.0.1:8091';
const PAGE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'index.html');
const QRCODE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'qrcode.js');
const PASSWORD_FILE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'senha.json');
const HISTORY_FILE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'history.json');
const SITES_FILE = path.join(path.dirname(fileURLToPath(import.meta.url)), 'sites.json');
const TOOLS_DIR = path.join(path.dirname(fileURLToPath(import.meta.url)), 'tools');

// Prefere o binário portátil em tools/ffmpeg (instalado pelo Setup do app) ao
// ffmpeg do PATH. Assim o Anime4K funciona mesmo sem ffmpeg instalado no sistema.
function toolBin(exe) {
  const local = path.join(TOOLS_DIR, 'ffmpeg', `${exe}.exe`);
  return fs.existsSync(local) ? local : exe;
}

// O endereço da placa que chega na TV: com VPN ou máquina virtual, a primeira da lista pode ser outra.
// O connect do UDP só consulta a rota do Windows; nada é enviado.
let lanIp = null;
function refreshLan(tvHost) {
  const s = dgram.createSocket('udp4').unref().on('error', () => {});
  s.connect(53, tvHost ?? '192.0.2.1', (e) => { try { lanIp = e ? null : s.address().address; } catch { lanIp = null; } s.close(); }); // sem rede, vem com erro
}
function lanAddress() {
  if (lanIp) return lanIp;
  for (const list of Object.values(os.networkInterfaces()))
    for (const i of list ?? [])
      if (i.family === 'IPv4' && !i.internal && !i.address.startsWith('169.254.')) return i.address;
  return 'localhost';
}

// Grava ao lado e troca: faltar luz no meio não deixa a senha ou o histórico pela metade.
export function saveJson(file, data) {
  const text = JSON.stringify(data, null, 2), tmp = `${file}.tmp`;
  fs.writeFileSync(tmp, text, { flush: true });
  try { fs.renameSync(tmp, file); } catch { fs.writeFileSync(file, text); fs.rmSync(tmp, { force: true }); } // antivírus segurando o arquivo
}

// ---------- Senha ----------
export class Auth {
  constructor(file) {
    this.file = file;
    this.lock = new Map();
    let saved = {};
    // Só um arquivo estragado vira senha nova; se não der para ler, o erro aparece e a senha fica onde está.
    try { if (fs.existsSync(file)) saved = JSON.parse(fs.readFileSync(file, 'utf8')) ?? {}; } catch (e) { if (!(e instanceof SyntaxError)) throw e; }
    this.salt = saved.salt || null;
    this.hash = saved.hash || null;
    this.secret = saved.secret || randomBytes(32).toString('hex');
    if (!saved.secret) this.save();
  }
  save() { saveJson(this.file, { salt: this.salt, hash: this.hash, secret: this.secret }); }
  get configured() { return Boolean(this.hash); }
  digest(password) { return createHmac('sha256', this.salt).update(password).digest('hex'); }
  cookie() { return createHmac('sha256', this.secret).update('senpaicast-v1').digest('hex'); }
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
    const cookie = /(?:^|;\s*)senpaicast=([a-f0-9]{64})(?:;|$)/.exec(req.headers.cookie || '')?.[1];
    if (!cookie) return false;
    return timingSafeEqual(Buffer.from(cookie), Buffer.from(this.cookie()));
  }
  loginCookie() { return `senpaicast=${this.cookie()}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000`; }
}

// ---------- Histórico ----------
// Episódios que tocaram na TV (mais recentes primeiro, sem repetir) e o último
// link usado. Persiste em disco pra sobreviver a restart e valer no celular também.
export class History {
  constructor(file = null) {
    this.file = file;
    let saved = {};
    if (file) { try { saved = JSON.parse(fs.readFileSync(file, 'utf8')); } catch {} }
    this.items = Array.isArray(saved.items) ? saved.items : [];
    this.lastLink = typeof saved.lastLink === 'string' ? saved.lastLink : null;
  }
  save() {
    if (!this.file) return;
    try { saveJson(this.file, { lastLink: this.lastLink, items: this.items }); } catch {}
  }
  link(url) { this.lastLink = url; this.save(); }
  record({ link, episode, title, number, enhance, fast, audio, mode }) {
    const key = `${link}|${episode ?? ''}`;
    this.items = this.items.filter((it) => `${it.link}|${it.episode ?? ''}` !== key);
    this.items.unshift({ link, episode: episode ?? null, title: title ?? null, number: number ?? null, enhance: !!enhance, fast: !!fast, audio: audio ?? null, mode: mode ?? null, at: Date.now() });
    this.items = this.items.slice(0, 30);
    if (parseLink(link)) this.lastLink = link; // um arquivo do PC não toma o campo do link
    this.save();
  }
  clear() { this.items = []; this.save(); }
}

// ---------- Castor ----------
// Atualiza o estado do cast a partir de um evento do Watch.
export function applyUpdate(cast, event) {
  const status = event.status;
  if (cast.phase === 'ended' || cast.phase === 'failed') return; // já acabou; um relato atrasado não o traz de volta
  if (status) {
    const phase = Object.keys(status)[0];
    if (phase) cast.phase = phase;
    const body = status[phase] ?? {};
    if (body.playhead) {
      let pos = body.playhead.position == null ? null : parseFloat(body.playhead.position);
      // Depois de um Seek a TV ainda reporta a posição antiga por alguns segundos.
      // Seguramos o alvo até o relato alcançá-lo (ou estourar o prazo), senão a
      // barra volta e o próximo ±30s seria calculado em cima da posição velha.
      if (cast.seekTarget != null && pos != null) {
        // O relato vem a cada 5 s, então a TV já pode ter passado um pouco do alvo.
        if (pos > cast.seekTarget - 5 && pos < cast.seekTarget + 15 || Date.now() - cast.seekAt > 10_000) cast.seekTarget = null;
        else pos = cast.seekTarget;
      }
      cast.position = pos;
      if (pos != null) { cast.heard = true; cast.offset = pos; cast.posBase = 0; cast.tickAt = Date.now(); }
      cast.paused = Boolean(body.playhead.paused); // vale também a pausa feita no controle da TV
      cast.duration = body.playhead.duration == null ? (cast.duration ?? null) : parseFloat(body.playhead.duration);
    }
    cast.paused ??= false;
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
  if (/UNREACHABLE/.test(code)) return 'A TV parou de responder. Veja se ela está ligada e na mesma rede.';
  return `O Castor não conseguiu passar este vídeo na TV. ${(failed.message ?? '').slice(0, 200)}`.trim();
}

export class Castor {
  constructor(api = CASTOR) { this.api = api; this.device = null; this.cast = null; this.enhancer = null; this.onEnded = null; }
  async request(method, message = {}, streaming = false) {
    // Watch é um stream Connect: o pedido também vai num envelope (1 byte de flags + 4 de tamanho).
    const json = Buffer.from(JSON.stringify(message)), head = Buffer.alloc(5);
    head.writeUInt32BE(json.length, 1);
    const res = await fetch(`${this.api}/castor.v1.${method}`, {
      method: 'POST',
      headers: { 'Content-Type': streaming ? 'application/connect+json' : 'application/json' },
      body: streaming ? Buffer.concat([head, json]) : json,
      signal: streaming ? undefined : AbortSignal.timeout(30_000),
    });
    if (!res.ok) {
      const data = await res.json().catch(() => ({}));
      throw new Error(data.message || data.error || `Castor respondeu ${res.status}`);
    }
    return res;
  }
  async call(method, message = {}) { return (await this.request(method, message)).json(); }
  async findTv() {
    const { devices = [] } = await this.call('DeviceService/ListDevices', {});
    const tv = devices.find((d) => d.type === 'DEVICE_TYPE_DLNA' || d.type === 'DEVICE_TYPE_CHROMECAST');
    this.device = tv ? { id: tv.id, name: tv.name, type: tv.type } : null;
    this.tvHost = /\d+(\.\d+){3}/.exec(tv?.address)?.[0];
    return this.device;
  }
  async start(url, streamUrl, { delivery, enhanceId, enhanceMode, duration, headers, captions } = {}) {
    if (!enhanceId) this.enhancer?.stop();
    const tv = await this.findTv();
    if (!tv) throw new Error('Não achei a TV na rede. Ligue a TV e tente de novo.');
    const lang = { languages: ['pt', 'por'] };
    const preferences = { audio: lang, subtitles: { preferences: lang } };
    if (delivery) preferences.delivery = delivery;
    // headers = replay da origem (CDN que exige Referer); captions = WebVTT que o
    // Castor serve/queima pro DLNA, escolhendo o idioma das preferences.
    const stream = streamUrl ? { url: streamUrl, ...(headers ? { headers } : {}), ...(captions?.length ? { captions } : {}) } : null;
    const { castId } = await this.call('CastService/Cast', {
      target: { deviceId: tv.id },
      source: stream ? { stream } : sourceFor(url),
      preferences,
    });
    this.cast = { id: castId, url, device: tv.name, phase: 'connecting', position: null, duration: duration ?? null, volume: 1, muted: false, paused: false, enhanceId: enhanceId ?? null, enhanceMode: enhanceMode ?? null, offset: 0, posBase: 0, tickAt: Date.now(), seekTarget: null, seekAt: 0 };
    this.watch(this.cast).catch(() => {});
  }
  // A TV diz onde está a cada 5 s; entre um relato e outro, a posição anda pelo relógio.
  // TV que nunca diz fica só no relógio, que aí também percebe o fim.
  tickEnhance() {
    const c = this.cast;
    if (!c || !(c.enhanceId || c.heard) || c.phase === 'failed' || c.phase === 'ended') return;
    const now = Date.now();
    if (!c.paused && c.phase === 'casting') c.posBase += (now - c.tickAt) / 1000;
    c.tickAt = now;
    if (c.phase !== 'casting') return; // a TV ainda está abrindo
    const pos = c.offset + c.posBase;
    c.position = c.duration != null ? Math.min(pos, c.duration) : pos;
    // O Castor leva uns 15 s para avisar o fim; a folga de 3 s é para não cortar o finalzinho.
    if (c.enhanceId && c.duration != null && pos >= c.duration + (c.heard ? 3 : 0)) { c.phase = 'ended'; c.stopped = true; this.onEnded?.(false); }
  }
  // Acompanha o vídeo até o Castor dizer como acabou. Conexão que cai antes disso (o fetch
  // desiste após 5 min sem novidade, como numa pausa longa) é refeita.
  async watch(cast) {
    let over = false;
    for (let misses = 0; !over && misses < 3 && !cast.stopped;) {
      let heard = false;
      try { over = await this.follow(cast, () => { heard = true; }); } catch {}
      misses = heard ? 0 : misses + 1;
      if (!over) await new Promise((r) => setTimeout(r, 1000));
    }
    if (cast.stopped) return;
    if (!over && cast.phase !== 'failed') { cast.phase = 'failed'; cast.error = 'O Castor parou de responder.'; }
    if (this.cast !== cast) return;
    // Falhou (TV desligada queimaria a fila inteira) ou, longe do fim, saíram do vídeo pela TV: o próximo fica pronto, sem entrar sozinho.
    this.onEnded?.(cast.phase === 'failed' || !!cast.heard && cast.duration != null && cast.duration - cast.position > 60);
  }
  // Cada mensagem vem num envelope de 5 bytes seguido do JSON. Flags com bit 2 = fim da conexão.
  async follow(cast, onUpdate) {
    const res = await this.request('CastService/Watch', { castId: cast.id }, true);
    let over = false;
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
        onUpdate();
        if (event.ended) over = true;
      }
    }
    return over;
  }
  async control(action, position) {
    const cast = this.cast;
    if (!cast || cast.phase === 'ended') throw new Error('Nada está tocando agora.');
    const method = { pause: 'Pause', resume: 'Resume', stop: 'Stop', seek: 'Seek' }[action];
    const message = { castId: cast.id };
    let undo = null;
    if (action === 'seek') {
      message.position = `${+position.toFixed(3)}s`; // o Castor recusa mais de 9 casas decimais
      // O alvo é marcado antes do comando: cliques seguidos de ±30s precisam
      // somar a partir do alvo anterior, não da posição que a TV ainda reporta.
      undo = { position: cast.position, offset: cast.offset, posBase: cast.posBase, tickAt: cast.tickAt, seekTarget: cast.seekTarget ?? null, seekAt: cast.seekAt ?? 0 };
      cast.seekTarget = position;
      cast.seekAt = Date.now();
      if (cast.enhanceId) { cast.offset = position; cast.posBase = 0; cast.tickAt = Date.now(); }
      cast.position = position;
    }
    if (action === 'stop') cast.stopped = true;
    try {
      await this.call(`CastService/${method}`, message);
    } catch (e) {
      cast.stopped = false;
      if (undo) Object.assign(cast, undo);
      throw e;
    }
    if (action === 'pause') { this.tickEnhance(); cast.paused = true; }
    if (action === 'resume') { cast.tickAt = Date.now(); cast.paused = false; }
    // Para a sessão do cast atual — não a última preparada, que pode ser o
    // próximo da fila ainda transcodificando.
    if (action === 'stop') { cast.phase = 'ended'; this.enhancer?.stop(cast.enhanceId); }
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
  if (!data) throw new Error('O AnimeFire mudou a resposta. O Senpai Cast pode precisar de atualização.');
  return data;
}

async function animefireEpisodes(animeId) {
  const data = await animefireApi(`/anime/${animeId}`);
  const title = Object.values(data.hero?.titles ?? {})[0] ?? 'Anime';
  const episodes = (data.episodes ?? []).map(({ id, season, number, title, audio }) => ({ id, season, number, title, audio }));
  if (!episodes.length) throw new Error('Esse anime ainda não tem episódios no AnimeFire.');
  return { title, episodes };
}

async function animefireStream(episodeId, audio) {
  const data = await animefireApi(`/episode/${episodeId}`);
  const available = (data.streams ?? []).filter((s) => !s.is_offline && s.url);
  if (!available.length) throw new Error('Este episódio está fora do ar no AnimeFire.');
  // Cada stream é uma faixa (dublado/legendado). Usa a pedida; se o episódio só
  // tem a outra, cai nela em vez de falhar.
  const wanted = audio === 'legendado' || audio === 'dublado' ? audio : null;
  const stream = (wanted && available.find((s) => (s.audio ?? '').toLowerCase() === wanted)) || available[0];
  if (!stream.url.startsWith('https://')) throw new Error('O AnimeFire devolveu um link de vídeo inválido.');
  return stream.url;
}

// ---------- Sites WordPress + Blogger ----------
// Família de sites (AnimesOnline e parecidos) com URL por episódio e o vídeo num
// iframe do Blogger direto no HTML. O Blogger entrega o MP4 do googlevideo, que é
// preso ao IP de quem buscou: como o Castor roda no mesmo PC, forçamos o relay.
const WP_SITES = [
  { name: 'AnimesOnline', host: /^(www\.)?animesonlinecc\.to$/, origin: 'https://animesonlinecc.to' },
  { name: 'AnimesOnline.cloud', host: /^(www\.)?animesonline\.cloud$/, origin: 'https://animesonline.cloud' },
];

export function wpSite(url, sites = null) {
  const u = new URL(url);
  const site = WP_SITES.find((s) => s.host.test(u.hostname));
  if (site) {
    const anime = /^\/anime\/([a-z0-9-]+)\/?$/i.exec(u.pathname);
    if (anime) return { site, type: 'anime', slug: anime[1] };
    const episode = /^\/episodio\/([a-z0-9-]+)\/?$/i.exec(u.pathname);
    if (episode) return { site, type: 'episode', slug: episode[1] };
    return null;
  }
  const s = sites?.forHost(u.hostname);
  if (s?.kind === 'wp') {
    const m = /^\/(anime|episodio)\/([^/]+)\/?$/i.exec(u.pathname);
    if (m) return { site: { name: s.name, origin: s.origin }, type: m[1].toLowerCase() === 'anime' ? 'anime' : 'episode', slug: m[2] };
  }
  return null;
}

function wpEpisodeUrl(value, sites) {
  const u = parseLink(value);
  return u && wpSite(u, sites)?.type === 'episode' ? u : null;
}

async function fetchHtml(url, { referer, name = 'O site', accept = 'text/html', timeoutMs = 20_000 } = {}) {
  let res;
  try {
    res = await fetch(url, {
      headers: { 'User-Agent': BROWSER_UA, Accept: accept, ...(referer ? { Referer: referer } : {}) },
      signal: AbortSignal.timeout(timeoutMs),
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
  const height = GOOGLEVIDEO_HEIGHT;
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

function pageTitle(html, fallback) {
  const raw = (html.match(/<meta property="og:title" content="([^"]*)"/) || [])[1] ?? '';
  if (!raw) return fallback;
  return raw.replace(/\s*online\s*$/i, '').trim() || raw;
}

async function wpEpisodes(site, animeUrl) {
  const html = await fetchHtml(animeUrl, { name: site.name });
  const title = pageTitle(html, 'Anime');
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

// ---------- TopAnimes ----------
// DooPlay. Antes os players vinham prontos no HTML do episódio (source-player-N);
// desde dez/2026 o site os esconde atrás de um "protetor": botões .tap-open
// (servidores) + nonce no script; admin-ajax (action=tap_secure_issue) emite um
// link que leva a metilinksemvoce.site → bridge.php → topanimeshd.php?token=...
// (página com timer de ~30s); o unlock devolve topanimes.org/player.php?id=...,
// que tem o iframe do player de verdade. O 1º servidor (Zuplay) é HTML com
// jwplayer: MP4 progressivo do episódio INTEIRO em 1080p; a CDN dele (Akamai)
// só abre com Referer + Sec-Fetch-Dest: video, então o stream vai com esses
// headers pro Castor (que serve a TV). O 2º (Vidstreaming) devolve JSON com as
// faixas HLS (SD=720p, LD=540p, FD=360p) e as legendas WebVTT em vários idiomas
// quando chamado com Accept: application/json e o Referer da página do player.
// É o plano B quando o MP4 não abre. Os demais (aviso/?url=) levam a players
// externos bloqueados. O layout antigo (iframes direto no HTML) segue aceito.
export function topanimesKind(url) {
  const u = new URL(url);
  if (!/^(www\.)?topanimes\.org$/.test(u.hostname)) return null;
  if (/^\/animes\/[a-z0-9_-]+\/?$/i.test(u.pathname)) return 'anime';
  if (/^\/episodio\/[a-z0-9_-]+\/?$/i.test(u.pathname)) return 'episode';
  return null;
}

export function topanimesParseEpisodes(html, origin) {
  const found = [];
  const seen = new Set();
  for (const m of html.matchAll(/<div class=['"]episodiotitle['"]><a href=['"]([^'"]+)['"][^>]*>([^<]*)</gi)) {
    let href;
    try { href = new URL(m[1].replace(/&amp;/g, '&'), origin).href; } catch { continue; }
    if (seen.has(href)) continue;
    seen.add(href);
    const n = /-episodio-(\d+)/i.exec(href);
    const title = m[2].trim().replace(/^epis[oó]dio\s+\d+\s*[-–:]?\s*/i, '').trim() || null;
    found.push({ num: n ? +n[1] : null, url: href, title });
  }
  found.sort((a, b) => (a.num ?? Infinity) - (b.num ?? Infinity));
  return found.map((e, i) => ({ id: e.url, season: 1, number: e.num ?? i + 1, title: e.title }));
}

export function topanimesPlayerFrames(html) {
  return [...html.matchAll(/<div[^>]*id=['"]source-player-\d+['"][^>]*>[\s\S]{0,600}?<iframe[^>]*src=['"]([^'"]+)['"]/gi)]
    .map((m) => m[1].replace(/&amp;/g, '&'));
}

// Dados do "protetor" no HTML do episódio: id do episódio, nonce do
// tap_secure_issue, números dos servidores (.tap-open data-num) e o
// admin-ajax que emite o link (o fetch aparece no mesmo script).
export function protectorAccess(html, pageUrl) {
  const block = /\{[^{}]{0,400}\baction\s*:\s*["']tap_secure_issue["'][^{}]{0,400}\}/.exec(html);
  if (!block) return null;
  const episode = /\bepisode\s*:\s*["'](\d+)["']/.exec(block[0])?.[1];
  const nonce = /\bnonce\s*:\s*["']([^"']+)["']/.exec(block[0])?.[1];
  if (!episode || !nonce) return null;
  const nums = [];
  for (const m of html.matchAll(/<button\b[^>]*>/gi)) {
    if (!/\btap-open\b/.test(m[0])) continue;
    const n = /\bdata-num=["'](\d+)["']/i.exec(m[0])?.[1];
    if (n && !nums.includes(n)) nums.push(n);
  }
  let ajaxUrl = new URL('/wp-admin/admin-ajax.php', pageUrl).href;
  const after = html.slice(block.index + block[0].length, block.index + block[0].length + 1200);
  const fetchUrl = /fetch\(\s*["']([^"']+)["']/.exec(after)?.[1]?.replace(/\\\//g, '/');
  if (fetchUrl) {
    try {
      const u = new URL(fetchUrl, pageUrl);
      if ((u.protocol === 'http:' || u.protocol === 'https:') && /\.php(\?|$)|admin-ajax/i.test(u.pathname)) ajaxUrl = u.href;
    } catch {}
  }
  return { episode, nonce, nums: nums.length ? nums : ['1'], ajaxUrl };
}

const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

function topanimesCookieJar() {
  const jar = new Map();
  return {
    header: () => [...jar].map(([k, v]) => `${k}=${v}`).join('; '),
    save: (res) => {
      for (const c of res.headers?.getSetCookie?.() ?? []) {
        const p = c.split(';')[0], i = p.indexOf('=');
        if (i > 0) jar.set(p.slice(0, i), p.slice(i + 1));
      }
    },
  };
}

// Mensagem do que está acontecendo em cada pedido em andamento (resolvedor,
// protetor, preparo). A UI lê em /api/state e mostra em tempo real.
const activities = new Map();
let nextActivity = 1;
function beginActivity() {
  const id = nextActivity++;
  return {
    set(text) { if (text) activities.set(id, { text, at: Date.now() }); else activities.delete(id); },
    done() { activities.delete(id); },
  };
}
function currentActivity() {
  let best = null;
  for (const a of activities.values()) if (!best || a.at > best.at) best = a;
  return best?.text ?? null;
}

// Passa pelo "protetor" de um servidor: emite o link (admin-ajax), segue a
// página "Preparando player..." (destination/bridge.php), espera o timer do
// topanimeshd.php (425 + wait) e devolve a URL do player.php.
async function protectorProtect(epUrl, access, num, progress = null) {
  const jar = topanimesCookieJar();
  try {
    const origin = new URL(epUrl).origin;
    const go = async (url, { referer, accept = 'text/html', method, body } = {}) => {
      const res = await fetch(url, {
        method,
        body,
        redirect: 'manual',
        headers: {
          'User-Agent': BROWSER_UA, Accept: accept,
          ...(referer ? { Referer: referer } : {}),
          ...(body ? { Origin: origin, 'Content-Type': 'application/x-www-form-urlencoded' } : {}),
          ...(jar.header() ? { Cookie: jar.header() } : {}),
        },
        signal: AbortSignal.timeout(20_000),
      });
      jar.save(res);
      return res;
    };
    let res = await go(access.ajaxUrl || new URL('/wp-admin/admin-ajax.php', epUrl).href, {
      referer: epUrl, accept: 'application/json', method: 'POST',
      body: new URLSearchParams({ action: 'tap_secure_issue', episode: access.episode, num, nonce: access.nonce }),
    });
    const issued = await res.json().catch(() => null);
    const prot = issued?.success && typeof issued?.data?.url === 'string' ? issued.data.url : null;
    if (!res.ok || !prot || !/^https?:\/\//i.test(prot)) return null;

    res = await go(prot, { referer: epUrl });
    const protPage = await res.text();
    const dest = /var\s+destination\s*=\s*["']([^"']+)["']/.exec(protPage)?.[1];
    if (!dest) return null;
    const bridge = new URL(dest.replace(/&amp;/g, '&'), prot).href;

    res = await go(bridge, { referer: prot });
    let finalUrl = res.status >= 300 && res.status < 400 ? res.headers.get('location') : null;
    if (finalUrl) finalUrl = new URL(finalUrl, bridge).href;
    else {
      const html = await res.text();
      const meta = /http-equiv=["']refresh["'][^>]*content=["'][^"']*url=([^"';]+)/i.exec(html)?.[1];
      if (!meta) return null;
      finalUrl = new URL(meta.replace(/&amp;/g, '&'), bridge).href;
    }
    if (!/^https?:\/\//i.test(finalUrl)) return null;

    res = await go(finalUrl, { referer: bridge });
    await res.text().catch(() => '');

    const unlockUrl = new URL(finalUrl);
    unlockUrl.searchParams.set('unlock', '1');
    const deadline = Date.now() + 45_000;
    while (Date.now() < deadline) {
      res = await go(unlockUrl.href, { referer: finalUrl, accept: 'application/json' });
      const data = await res.json().catch(() => null);
      if (res.ok && data?.ok && typeof data?.proplayer === 'string' && /^https?:\/\//i.test(data.proplayer)) return data.proplayer;
      const wait = Number(data?.wait);
      if (res.status === 425 && wait > 0) {
        progress?.(`Aguardando o protetor liberar o player… ${Math.max(1, Math.round(wait))}s`);
        await sleep(Math.min(wait, 5) * 1000);
      } else return null;
    }
    return null;
  } catch { return null; }
}

// player.php?id=... tem o iframe do player de verdade; busca a resposta do
// player (JSON com mídias/legendas ou HTML com jwplayer).
async function protectorPlayerReply(proplayer) {
  let page;
  try { page = await fetchHtml(proplayer, { name: 'O player' }); } catch { return null; }
  const url = iframeSrcs(page, proplayer)[0];
  if (!url) return null;
  try {
    const reply = await fetchHtml(url, { referer: proplayer, name: 'O player', accept: 'application/json' });
    return { url, referer: proplayer, reply };
  } catch { return null; }
}

// O rótulo do site engana: SD é 720p, LD é 540p e FD é 360p (ffprobe).
const TAP_QUALITY = { SD: 3, LD: 2, FD: 1 };

async function topanimesEpisodes(animeUrl) {
  const html = await fetchHtml(animeUrl, { name: 'O TopAnimes' });
  const episodes = topanimesParseEpisodes(html, new URL(animeUrl).origin);
  if (!episodes.length) throw new Error('Não achei episódios nesse anime no TopAnimes.');
  const t = /<title>\s*Assistir\s+(.+?)\s+Online\s+em/i.exec(html);
  return { title: t ? t[1].trim() : 'Anime', episodes };
}

// Vídeos do jwplayer no HTML do player: a fonte em variáveis (var V="...")
// ou em JSON ({"file":"...","label":"1080p"}).
export function topanimesPlayerVideos(html) {
  const found = [];
  const seen = new Set();
  const add = (raw, label) => {
    const url = String(raw).replace(/\\\//g, '/').trim();
    if (!/^https?:\/\//i.test(url) || seen.has(url)) return;
    seen.add(url);
    found.push({ url, label: label ?? null });
  };
  for (const m of html.matchAll(/\bvar\s+V\s*=\s*"([^"]+)"/gi)) add(m[1], null);
  for (const m of html.matchAll(/\{[^{}]{0,4000}?\bfile\b["']?\s*:\s*(?:"([^"]+)"|'([^']+)')[^{}]{0,400}?\}/gi)) {
    const lb = /\blabel\b["']?\s*:\s*(?:"([^"]*)"|'([^']*)')/i.exec(m[0]);
    add(m[1] ?? m[2], lb ? (lb[1] ?? lb[2]) : null);
  }
  return found;
}

// Código de 2-3 letras pro Castor, que só aceita ^[a-z]{2,3}$.
export function topanimesLang(label) {
  const raw = String(label ?? '');
  const l = raw.toLowerCase();
  if (/^(?:pt|por)\b/.test(l)) return 'pt';
  if (/^(?:en|eng)\b/.test(l)) return 'en';
  if (/^(?:es|spa)\b/.test(l)) return 'es';
  if (/^(?:fr|fre|fra)\b/.test(l)) return 'fr';
  if (/^(?:id|ind)\b/.test(l)) return 'id';
  if (/^(?:fil|tl)\b/.test(l)) return 'fil';
  if (/^(?:zh|chi|zho)\b/.test(l)) return 'zh';
  if (/^(?:ar|ara)\b/.test(l)) return 'ar';
  if (/^(?:ru|rus)\b/.test(l)) return 'ru';
  if (/^(?:tr|tur)\b/.test(l)) return 'tr';
  if (/^(?:vi|vie)\b/.test(l)) return 'vi';
  if (/^(?:th|tha)\b/.test(l)) return 'th';
  if (/^(?:ms|may)\b/.test(l)) return 'ms';
  if (l.includes('portug')) return 'pt';
  if (l.includes('english')) return 'en';
  if (l.includes('espa')) return 'es';
  if (l.includes('fran')) return 'fr';
  if (raw.includes('عرب')) return 'ar';
  if (raw.includes('рус')) return 'ru';
  if (l.includes('türk')) return 'tr';
  if (l.includes('tiếng việt')) return 'vi';
  if (raw.includes('ไทย')) return 'th';
  if (l.includes('filipino')) return 'fil';
  if (l.includes('indonesia')) return 'id';
  if (l.includes('melayu')) return 'ms';
  if (raw.includes('中文')) return 'zh';
  return null;
}

// Confere se a CDN do MP4 aceita o link com o Referer da página do player.
// A Akamai (cdn1-img.png.booonceivu.shop) também exige Sec-Fetch-Dest: video + Sec-Fetch-Mode — sem eles, 403.
async function topanimesReachable(url, playerPage) {
  try {
    const res = await fetch(url, { headers: { 'User-Agent': BROWSER_UA, Referer: playerPage, 'Sec-Fetch-Dest': 'video', 'Sec-Fetch-Mode': 'no-cors', Range: 'bytes=0-0' }, signal: AbortSignal.timeout(10_000) });
    try { await res.body?.cancel?.(); } catch {}
    const ct = res.headers?.get?.('content-type') ?? '';
    return (res.status === 200 || res.status === 206) && /^video\//i.test(ct);
  } catch { return false; }
}

async function topanimesStream(epUrl, progress = null) {
  progress?.('Abrindo a página do episódio no TopAnimes…');
  const html = await fetchHtml(epUrl, { name: 'O TopAnimes' });
  let hls = null, mp4 = null;
  const captions = [], capSeen = new Set();

  // Resposta JSON do player (Vidstreaming): mídias HLS e legendas WebVTT.
  const takeJson = (reply, playerUrl) => {
    let data = null;
    try { data = JSON.parse(reply); } catch {}
    if (!data || typeof data !== 'object' || !Array.isArray(data.midias)) return false;
    for (const l of Array.isArray(data.legendas) ? data.legendas : []) {
      if (typeof l?.url !== 'string' || !/^https?:\/\//i.test(l.url) || capSeen.has(l.url)) continue;
      const label = typeof l.label === 'string' ? l.label : '', lang = topanimesLang(label);
      if (!lang) continue;
      capSeen.add(l.url);
      captions.push({ url: l.url, language: lang, name: label });
    }
    const best = data.midias
      .filter((m) => typeof m?.url === 'string' && /^https?:\/\//i.test(m.url))
      .sort((a, b) => (TAP_QUALITY[(b.qualidade ?? '').toUpperCase()] ?? 0) - (TAP_QUALITY[(a.qualidade ?? '').toUpperCase()] ?? 0));
    if (!hls && best.length) hls = { streamUrl: best[0].url, referer: playerUrl, format: 'hls' };
    return true;
  };

  const players = [];
  const access = protectorAccess(html, epUrl);
  if (access) {
    progress?.('Passando pelo protetor do TopAnimes…');
    // O timer do protetor é ~30s por servidor: emite e espera todos em paralelo.
    const pages = await Promise.all(access.nums.map((num) => protectorProtect(epUrl, access, num, progress)));
    progress?.('Abrindo o player do TopAnimes…');
    const replies = await Promise.all(pages.filter(Boolean).map((p) => protectorPlayerReply(p)));
    for (const r of replies) if (r) players.push(r);
  } else {
    for (const frame of topanimesPlayerFrames(html)) {
      let url;
      try { url = new URL(frame, epUrl).href; } catch { continue; }
      if (/^(www\.)?topanimes\.org$/.test(new URL(url).hostname)) continue; // aviso: leva a players externos bloqueados
      try {
        const reply = await fetchHtml(url, { referer: epUrl, name: 'O player', accept: 'application/json' });
        players.push({ url, referer: url, reply });
      } catch {}
    }
  }
  for (const { url, referer, reply } of players) {
    if (takeJson(reply, url)) continue;
    if (mp4) continue;
    for (const v of topanimesPlayerVideos(reply)) {
      progress?.(`Conferindo o vídeo${v.label ? ` em ${v.label}` : ''}…`);
      if (await topanimesReachable(v.url, referer)) { mp4 = { streamUrl: v.url, referer }; break; }
    }
  }
  const pt = captions.find((c) => c.language === 'pt');
  const headers = { 'User-Agent': BROWSER_UA, 'Sec-Fetch-Dest': 'video', 'Sec-Fetch-Mode': 'no-cors' };
  // O MP4 1080p do 1º servidor já vem com legenda PT-BR embutida (hardsub):
  // queimar a VTT do 2º servidor por cima duplicaria a legenda. Ela vale só
  // pro HLS do 2º servidor, que é o vídeo cru. tap4 invalida o cache antigo.
  if (mp4) return { ...mp4, delivery: 'DELIVERY_SERVE', headers: { Referer: mp4.referer, ...headers }, cacheTag: 'tap4' };
  if (hls) {
    progress?.('O MP4 não abriu; usando o HLS (plano B)…');
    return { ...hls, headers: { Referer: hls.referer, ...headers }, captions: captions.length ? captions : undefined, subtitle: pt?.url, cacheTag: 'tap4' };
  }
  throw new Error('Não achei um vídeo tocável neste episódio no TopAnimes.');
}

// ---------- AnimesDigital ----------
// Tema próprio: anime em /anime/a/<id>, episódio em /video/a/<id> (lista em
// "item_ep" com o número no título). O vídeo vem num iframe do próprio site
// cujo caminho é a URL do Blogger em base64; o artigo do Blogger tem o token
// video.g, que entrega o MP4 do googlevideo — preso ao IP de quem buscou, então
// forçamos o relay (o Castor roda no mesmo PC).
export function animesdigitalKind(url) {
  const u = new URL(url);
  if (!/^(www\.)?animesdigital\.org$/.test(u.hostname)) return null;
  if (/^\/anime\/a\/[a-z0-9]+\/?$/i.test(u.pathname)) return 'anime';
  if (/^\/video\/a\/[a-z0-9]+\/?$/i.test(u.pathname)) return 'episode';
  return null;
}

export function animesdigitalParseEpisodes(html, origin) {
  const found = [];
  const seen = new Set();
  for (const m of html.matchAll(/<a href=["']([^"']*\/video\/a\/[a-z0-9]+\/?)["'][^>]*>([\s\S]*?)<\/a>/gi)) {
    let href;
    try { href = new URL(m[1], origin).href; } catch { continue; }
    if (seen.has(href)) continue;
    seen.add(href);
    const t = /class=["']title_anime["']>\s*([^<]+)/.exec(m[2])?.[1] ?? '';
    const n = /epis[oó]dio\s+(\d+(?:[.,]\d+)?)/i.exec(t);
    found.push({ id: href, season: 1, number: n ? +n[1].replace(',', '.') : found.length + 1, title: null });
  }
  return found.sort((a, b) => a.number - b.number);
}

async function animesdigitalEpisodes(animeUrl) {
  const html = await fetchHtml(animeUrl, { name: 'O AnimesDigital' });
  const episodes = animesdigitalParseEpisodes(html, new URL(animeUrl).origin);
  if (!episodes.length) throw new Error('Não achei episódios nesse anime no AnimesDigital.');
  const raw = (html.match(/<meta property="og:title" content="([^"]*)"/) || [])[1] ?? '';
  const title = raw.replace(/\s*Todos Episódios.*$/i, '').trim() || pageTitle(html, 'Anime');
  return { title, episodes };
}

async function animesdigitalStream(epUrl) {
  const html = await fetchHtml(epUrl, { name: 'O AnimesDigital' });
  for (const frame of iframeSrcs(html, epUrl)) { // o base64 do caminho já sai desembrulhado
    if (/blogger\.com\/video\.g/i.test(frame)) return bloggerStream(frame, epUrl);
    if (/blogspot\.com|blogger\.com/i.test(frame)) {
      const page = await fetchHtml(frame, { referer: epUrl, name: 'O Blogger' });
      const vg = /https:\/\/www\.blogger\.com\/video\.g\?token=[^"'\s]+/i.exec(page)?.[0];
      if (vg) return bloggerStream(vg, epUrl);
    }
  }
  throw new Error('Não achei um vídeo tocável neste episódio no AnimesDigital.');
}

// ---------- Players do site (genérico, aprovado pelos agentes) ----------
// Mesma análise feita à mão no TopAnimes: lista DooPlay e, no episódio, os
// players em iframe. Cada iframe é consultado com Accept: application/json e o
// Referer da página; o que responder JSON com mídias (midias[].url & cia.) ou
// HTML de jwplayer/Playerjs com o arquivo vira candidato. Só vale o primeiro
// que abrir de verdade (streamOk) — players com CDN bloqueada são pulados.
export function isEpisodeLikeUrl(url) {
  const { pathname } = new URL(url);
  return /\/(?:episodio|episode)(?:\/|-)|(?:^|\/)ep[-_]?\d+|-(?:episodio|episode)-\d+/i.test(pathname);
}

export function parseDooPlayEpisodes(html, origin) {
  // A sidebar ("Ongoing Anime" &c.) lista episódios de OUTRAS séries: fica de fora.
  const side = /<div[^>]*id=["']sidebar["']/i.exec(html);
  if (side) html = html.slice(0, side.index);
  // Temporadas (tema meusanimes/DooPlay): cada bloco tem <span class="se-t...">N</span>.
  const seasons = [...html.matchAll(/<span[^>]*class=["'][^"']*\bse-t\b[^"']*["'][^>]*>\s*(\d+)\s*<\/span>/gi)].map((m) => ({ pos: m.index, n: +m[1] }));
  const seasonAt = (pos) => { let s = 1; for (const x of seasons) { if (x.pos <= pos) s = x.n; else break; } return s; };
  const found = [];
  const seen = new Set();
  const add = (pos, hrefRaw, text) => {
    let href;
    try { href = new URL(hrefRaw.replace(/&amp;/g, '&'), origin).href; } catch { return; }
    const path = new URL(href).pathname;
    // DooPlay (/episodio/) e temas WordPress com o episódio no slug (-episode-N).
    if ((!/\/(episodio|episode|episodios|episodes)(\/|$)/i.test(path) && !/-(?:episodio|episode)-\d+/i.test(path)) || /\/feed\/?$/i.test(path) || seen.has(href)) return;
    seen.add(href);
    const nm = /(?:episodio|episode|ep)[-_. ]?(\d+)/i.exec(href) ?? /\d+/.exec(text ?? '');
    const title = (text ?? '').trim().replace(/^epis[oó]dio\s+\d+\s*[-–:]?\s*/i, '').trim() || null;
    found.push({ season: seasonAt(pos), num: nm ? +(nm[1] ?? nm[0]) : null, url: href, title });
  };
  // Layout DooPlay com episodiotitle (inclui <li class=...> com atributos).
  for (const m of html.matchAll(/<div[^>]*class=["'][^"']*episodiotitle[^"']*["'][^>]*>\s*<a[^>]*href=["']([^"']+)["'][^>]*>([^<]*)</gi))
    add(m.index, m[1], m[2]);
  if (!found.length)
    for (const m of html.matchAll(/<a[^>]*href=["']([^"']+)["'][^>]*>([^<]*)</gi)) add(m.index, m[1], m[2]);
  found.sort((a, b) => a.season - b.season || (a.num ?? Infinity) - (b.num ?? Infinity));
  return found.map((e, i) => ({ id: e.url, season: e.season, number: e.num ?? i + 1, title: e.title }));
}

export function iframeSrcs(html, pageUrl) {
  const list = [];
  const seen = new Set();
  const push = (raw) => {
    let u;
    try {
      u = new URL(raw.replace(/&amp;/g, '&'), pageUrl);
      if (u.protocol !== 'http:' && u.protocol !== 'https:') return;
      // Alguns sites (AnimesDigital) escondem a URL do player em base64 no caminho.
      const b64 = u.pathname.split('/').find((p) => /^[A-Za-z0-9_+-]{16,}={0,2}$/.test(p));
      if (b64) {
        try {
          const dec = Buffer.from(b64.replace(/-/g, '+').replace(/_/g, '/'), 'base64').toString('utf8');
          if (/^https?:\/\//i.test(dec)) u = new URL(dec);
        } catch {}
      }
      // Desembrulha o intermediário aviso/?url=... (leva ao player de verdade).
      const wrapped = u.searchParams.get('url');
      if (wrapped && /^https?:\/\//i.test(wrapped)) u = new URL(wrapped);
    } catch { return; }
    if (seen.has(u.href)) return;
    seen.add(u.href);
    list.push(u.href);
  };
  for (const m of html.matchAll(/<iframe\b[^>]*>/gi)) {
    const tag = m[0];
    for (const a of tag.matchAll(/\b(?:src|data-src|data-litespeed-src)=["']([^"']+)["']/gi)) push(a[1]);
    // Temas com iframe preguiçoso em base64 (animestream): data-csg="<base64 do iframe>".
    const csg = /\bdata-csg=["']([^"']+)["']/i.exec(tag)?.[1];
    if (csg) {
      try {
        const dec = Buffer.from(csg.replace(/-/g, '+').replace(/_/g, '/'), 'base64').toString('utf8');
        const inner = /<iframe[^>]*\b(?:src|data-src)=["']([^"']+)["']/i.exec(dec)?.[1];
        if (inner) push(inner);
      } catch {}
    }
  }
  // Temas WordPress (Gogoanime &c.): os players ficam em data-src, não em iframe.
  for (const m of html.matchAll(/<[^>]*\bplayer-type-link\b[^>]*>/gi)) {
    const src = /data-src=["']([^"']+)["']/i.exec(m[0])?.[1];
    if (src) push(src);
  }
  return list;
}

// Dailymotion: sites (donghua em geral) põem o player num iframe geo.dailymotion.com
// (?video=ID), num <script data-video="ID"> ou num iframe com data-player-config-url.
export function dailymotionIds(html, pageUrl = 'https://example.com/') {
  const ids = [];
  const seen = new Set();
  const add = (id) => {
    const v = String(id ?? '').trim();
    if (/^[A-Za-z0-9]{4,}$/.test(v) && !seen.has(v)) { seen.add(v); ids.push(v); }
  };
  const scan = (text) => {
    const decoded = String(text ?? '').replace(/&amp;/g, '&').replace(/&#038;/g, '&');
    for (const m of decoded.matchAll(/(?:geo\.)?dailymotion\.com\/player\/[\w.-]+\.html\?[^"'\s<>]*?\bvideo=([A-Za-z0-9]+)/gi)) add(m[1]);
    for (const m of decoded.matchAll(/dailymotion\.com\/embed\/video\/([A-Za-z0-9]+)/gi)) add(m[1]);
    for (const m of decoded.matchAll(/<script\b[^>]*dailymotion[^>]*>/gi)) {
      const v = /\bdata-video=["']([A-Za-z0-9]+)["']/i.exec(m[0])?.[1];
      add(v);
    }
    for (const m of decoded.matchAll(/\bdata-csg=["']([^"']+)["']/gi)) {
      try { scan(Buffer.from(m[1].replace(/-/g, '+').replace(/_/g, '/'), 'base64').toString('utf8')); } catch {}
    }
  };
  scan(html);
  return ids;
}

export function dailymotionConfigUrls(html, pageUrl) {
  const urls = [];
  const seen = new Set();
  for (const m of html.matchAll(/<iframe\b[^>]*\bdata-player-config-url=["']([^"']+)["']/gi)) {
    try {
      const u = new URL(m[1].replace(/&amp;/g, '&'), pageUrl).href;
      if (!seen.has(u)) { seen.add(u); urls.push(u); }
    } catch {}
  }
  return urls;
}

const isMediaUrl = (s) => /^https?:\/\//i.test(s) && (/\.(m3u8|mp4)(\?|$)/i.test(s) || /googlevideo\.com\/videoplayback/i.test(s));
// O googlevideo não tem extensão; a qualidade vem do itag (22=720p, 18=360p…).
const GOOGLEVIDEO_HEIGHT = { 18: 360, 22: 720, 37: 1080, 38: 2160, 59: 480, 78: 480 };
const googleVideoRank = (u) => /googlevideo\.com\/videoplayback/i.test(u) ? (GOOGLEVIDEO_HEIGHT[+new URL(u).searchParams.get('itag')] ?? 0) : 0;

// Fontes rotuladas de um player (HTML): jwplayer com file+label (o rótulo
// "1080p" vem aqui), var V="..." (a fonte que o TopAnimes usava), fileUrl=,
// <video src> e URLs .mp4/.m3u8/googlevideo soltas.
export function playerSourcesFromHtml(html) {
  const decoded = html.replace(/&amp;/g, '&').replace(/&quot;/g, '"').replace(/&#39;/g, "'").replace(/\\\//g, '/').replace(/\\u0026/g, '&').replace(/\\u003d/g, '=');
  const found = [];
  const seen = new Set();
  const add = (raw, label) => {
    const u = String(raw).replace(/\\+$/, '').trim();
    if (!isMediaUrl(u) || seen.has(u)) return;
    seen.add(u);
    found.push([u, String(label ?? '').trim() || null]);
  };
  for (const m of decoded.matchAll(/\{[^{}]{0,4000}?\bfile\b["']?\s*:\s*(?:"([^"]+)"|'([^']+)')[^{}]{0,400}?\}/gi)) {
    const lb = /\blabel\b["']?\s*:\s*(?:"([^"]*)"|'([^']*)')/i.exec(m[0]);
    add(m[1] ?? m[2], lb ? (lb[1] ?? lb[2]) : null);
  }
  for (const m of decoded.matchAll(/\bvar\s+V\s*=\s*"([^"]+)"/gi)) add(m[1], null);
  for (const m of decoded.matchAll(/["']file["']\s*:\s*["']([^"']+)["']/gi)) add(m[1], null);
  for (const m of decoded.matchAll(/["']?fileUrl["']?\s*[:=]\s*["']([^"']+)["']/gi)) add(m[1], null);
  for (const m of decoded.matchAll(/<(?:source|video)[^>]+src=["']([^"']+)["']/gi)) add(m[1], null);
  for (const m of decoded.matchAll(/https?:\/\/[^\s"'<>\\]+?\.(?:m3u8|mp4)(?:\?[^\s"'<>\\]*)?/g)) add(m[0], null);
  for (const m of decoded.matchAll(/https?:\/\/[^\s"'<>\\]*googlevideo\.com\/videoplayback[^\s"'<>\\]*/g)) add(m[0], null);
  return found;
}

// Fontes do JSON do player com o rótulo do objeto (label/qualidade/quality)
// — ex.: {"qualidade":"SD","url":"..."} ou {"file":"...","label":"1080p"}.
export function playerSourcesFromJson(json) {
  const found = [];
  const seen = new Set();
  const add = (raw, label) => {
    const u = String(raw).replace(/\\+$/, '').trim();
    if (!isMediaUrl(u) || seen.has(u)) return;
    seen.add(u);
    found.push([u, String(label ?? '').trim() || null]);
  };
  const walk = (v) => {
    if (Array.isArray(v)) { v.forEach(walk); return; }
    if (!v || typeof v !== 'object') return;
    let label = null;
    for (const k of Object.keys(v)) {
      if (!/^(?:label|qualidade|quality|resolution|resolucao)$/i.test(k)) continue;
      if (typeof v[k] === 'string' || typeof v[k] === 'number') label = String(v[k]);
    }
    for (const k of Object.keys(v)) {
      if (typeof v[k] === 'string') { if (isMediaUrl(v[k])) add(v[k], label); }
      else walk(v[k]);
    }
  };
  try { walk(JSON.parse(json)); } catch {}
  return found;
}

export function mediaUrlsFromJson(json) { return playerSourcesFromJson(json).map((s) => s[0]); }

export function mediaUrlsFromHtml(html) { return playerSourcesFromHtml(html).map((s) => s[0]); }

// Legendas WebVTT que os players trazem no JSON (legendas[]/subtitles[]/
// captions[]/tracks[]) com o código de idioma que o Castor aceita.
export function playerCaptionsFromJson(json) {
  const caps = [];
  const seen = new Set();
  const walk = (v) => {
    if (Array.isArray(v)) { v.forEach(walk); return; }
    if (!v || typeof v !== 'object') return;
    for (const key of Object.keys(v)) {
      const val = v[key];
      if (Array.isArray(val) && /^(?:legendas|subtitles|captions|tracks|subs)$/i.test(key)) {
        for (const item of val) {
          if (!item || typeof item !== 'object') continue;
          let url = null, label = null;
          for (const k of Object.keys(item)) {
            if (typeof item[k] !== 'string') continue;
            if (/^(?:url|file|src|link)$/i.test(k)) url ??= item[k];
            else if (/^(?:label|name|lang|language)$/i.test(k)) label ??= item[k];
          }
          if (!url || !/^https?:\/\//i.test(url) || seen.has(url)) continue;
          const lang = topanimesLang(label ?? '');
          if (!lang) continue;
          seen.add(url);
          caps.push({ url, language: lang, name: label ?? lang });
        }
      }
      walk(val);
    }
  };
  try { walk(JSON.parse(json)); } catch {}
  return caps;
}

// Qualidade pela altura no rótulo (1080p/720p/4K) ou pelo itag do googlevideo.
// Rótulos de HLS às vezes mentem (SD=720p no TopAnimes): só números contam
// e o stream ainda é conferido com Range antes de valer.
export function qualityRank(label, url) {
  let rank = googleVideoRank(url);
  if (!label) return rank;
  const l = String(label).toLowerCase();
  if (l.includes('4k') || l.includes('2160')) rank = Math.max(rank, 2160);
  const m = /(\d{3,4})p?\b/.exec(l);
  if (m && +m[1] >= 240 && +m[1] <= 4320) rank = Math.max(rank, +m[1]);
  return rank;
}

// ---------- Dailymotion (players geo.dailymotion.com dos sites de donghua) ----------
// O manifesto master (cdndirector.dailymotion.com) é barrado pra Node/ffmpeg
// (Cloudflare por TLS), mas abre no curl; as variantes/faixas em dmcdn.net
// abrem normalmente. Então buscamos o master pelo curl e servimos em
// /api/dm/<id>.m3u8 no próprio PC (o Castor e o ffmpeg leem do localhost).
const DM_PLAYLISTS = new Map();
const DM_SUBS = new Map();
let proxyBase = `http://127.0.0.1:${PORT}`;
export function setProxyBase(base) { proxyBase = String(base).replace(/\/$/, ''); }

async function curlText(url, referer) {
  return await new Promise((resolve, reject) => {
    const args = ['-sS', '--max-time', '20', '-A', BROWSER_UA];
    if (referer) args.push('-e', referer);
    args.push(url);
    const p = spawn('curl', args);
    let out = '', err = '';
    const timer = setTimeout(() => { try { p.kill(); } catch {} reject(new Error('curl demorou demais.')); }, 25_000);
    p.stdout.on('data', (d) => { out += d; });
    p.stderr.on('data', (d) => { err += d; });
    p.on('error', (e) => { clearTimeout(timer); reject(e); });
    p.on('close', (code) => { clearTimeout(timer); code === 0 ? resolve(out) : reject(new Error(err.trim() || `curl saiu com ${code}.`)); });
  });
}

export async function dailymotionMeta(id) {
  if (!/^[A-Za-z0-9]+$/.test(id)) return null;
  try {
    const txt = await fetchHtml(`https://www.dailymotion.com/player/metadata/video/${id}`, { name: 'O Dailymotion', accept: 'application/json', timeoutMs: 15_000 });
    return JSON.parse(txt);
  } catch { return null; }
}

export async function dailymotionPlaylist(id) {
  if (!/^[A-Za-z0-9]+$/.test(id)) return null;
  const hit = DM_PLAYLISTS.get(id);
  if (hit && Date.now() - hit.at < 5 * 60_000) return hit.text;
  const meta = await dailymotionMeta(id);
  const master = meta?.qualities?.auto?.[0]?.url ?? meta?.qualities?.auto?.url;
  if (typeof master !== 'string' || !/^https?:\/\//i.test(master)) return null;
  try {
    const text = await curlText(master, 'https://www.dailymotion.com/');
    if (!/^#EXTM3U/.test(text)) return null;
    DM_PLAYLISTS.set(id, { text, at: Date.now() });
    return text;
  } catch { return null; }
}

// As legendas do Dailymotion vêm em SRT; o Castor espera WebVTT.
export function srtToVtt(srt) {
  const body = String(srt).replace(/^\uFEFF/, '').replace(/\r\n/g, '\n').replace(/\r/g, '\n')
    .replace(/(\d{2}:\d{2}:\d{2}),(\d{3})/g, '$1.$2').trim();
  return `WEBVTT\n\n${body}\n`;
}

export async function dailymotionSubtitle(token) {
  const item = DM_SUBS.get(token);
  if (!item || Date.now() - item.at > 30 * 60_000) return null;
  try {
    const res = await fetch(item.url, { headers: { 'User-Agent': BROWSER_UA }, signal: AbortSignal.timeout(15_000) });
    if (!res.ok) return null;
    const text = await res.text();
    return /^WEBVTT/.test(text) ? text : srtToVtt(text);
  } catch { return null; }
}

async function dailymotionCandidate(id, verify) {
  const meta = await dailymotionMeta(id);
  if (!meta) return null;
  const master = meta.qualities?.auto?.[0]?.url ?? meta.qualities?.auto?.url;
  if (typeof master !== 'string' || !/^https?:\/\//i.test(master)) return null;
  if (verify && !(await dailymotionPlaylist(id))) return null;
  const caps = [];
  const data = meta.subtitles?.data;
  if (data && typeof data === 'object') {
    for (const [code, val] of Object.entries(data)) {
      const src = Array.isArray(val?.urls) ? val.urls[0] : null;
      if (typeof src !== 'string' || !/^https?:\/\//i.test(src)) continue;
      const language = /^[a-z]{2,3}$/i.test(code) ? code.toLowerCase() : topanimesLang(val?.label ?? code);
      if (!language) continue;
      const token = randomBytes(8).toString('hex');
      DM_SUBS.set(token, { url: src, at: Date.now() });
      caps.push({ url: `${proxyBase}/api/dm/subtitle/${token}`, language, name: val?.label || code });
    }
  }
  return { url: `${proxyBase}/api/dm/playlist/${id}`, captions: caps };
}

// Stream de um player de site aprovado. Lição do TopAnimes: o mesmo player
// devolve HLS 720p no JSON (Accept: application/json) e um jwplayer com MP4
// 1080p no HTML — então consultamos os dois, ficamos com a melhor qualidade
// rotulada (MP4 na frente em empate) e conferimos com Range + Referer da
// página do player (a CDN pode exigi-lo; sem ele a TV precisa do relay).
// Player dos sites "meus*" (serv01.meusdoramas.club/#/video/<tmdb>/<temporada>/<ep>/):
// é um SPA React que chama posts/get-video.php e devolve o token do Blogger (ou uma
// lista de arquivos rotulados). Chamamos a API direto, sem renderizar o JS.
export function meusPlayerVideo(frame) {
  let u;
  try { u = new URL(frame); } catch { return null; }
  const m = /^#\/video\/(\d+)\/(\d+)\/(\d+)\/?$/.exec(u.hash);
  return m ? { origin: u.origin, tmdb: m[1], season: m[2], episode: m[3] } : null;
}

export async function embedStream(epUrl, verify, progress = null) {
  progress?.('Abrindo a página do episódio…');
  const page = await fetchHtml(epUrl, { name: 'O site' });
  const candidates = [];
  const captions = [];
  const dmIds = [];
  const seenDm = new Set();
  const addDmHtml = (text) => {
    for (const id of dailymotionIds(text, epUrl)) if (!seenDm.has(id)) { seenDm.add(id); dmIds.push(id); }
  };
  addDmHtml(page);
  for (const cfgUrl of dailymotionConfigUrls(page, epUrl)) {
    try {
      const cfg = await fetchHtml(cfgUrl, { referer: epUrl, name: 'O player', accept: 'application/json', timeoutMs: 12_000 });
      const data = JSON.parse(cfg);
      if (typeof data?.video_id === 'string' && /dailymotion/i.test(`${data.provider ?? ''} ${data.library_url ?? ''}`) && !seenDm.has(data.video_id)) {
        seenDm.add(data.video_id);
        dmIds.push(data.video_id);
      }
    } catch {}
  }
  let order = 0;
  const add = (sources, referer) => {
    for (const [url, label] of sources) {
      if (candidates.some((c) => c.url === url)) continue;
      candidates.push({ url, referer, rank: qualityRank(label, url), hls: /\.m3u8(\?|$)/i.test(url), order: order++ });
    }
  };
  const looksJson = (s) => /^\s*[\[{]/.test(s);
  async function consumeHtml(frame, htmlReply, referer, httpReferer) {
    addDmHtml(htmlReply);
    if (looksJson(htmlReply)) {
      add(playerSourcesFromJson(htmlReply), referer);
      captions.push(...playerCaptionsFromJson(htmlReply));
      return;
    }
    add(playerSourcesFromHtml(htmlReply), referer);
    // Página do Blogger (artigo blogspot): o vídeo vem do token video.g.
    const vg = /https:\/\/www\.blogger\.com\/video\.g\?token=[^"'\s]+/i.exec(htmlReply)?.[0];
    if (vg) { try { add([[await bloggerStream(vg, httpReferer), null]], referer); } catch {} }
  }
  async function consumeReply(frame, reply, referer, httpReferer) {
    if (!looksJson(reply)) { await consumeHtml(frame, reply, referer, httpReferer); return; }
    const sources = playerSourcesFromJson(reply);
    add(sources, referer);
    captions.push(...playerCaptionsFromJson(reply));
    // O JSON traz só faixas HLS? A página HTML do player pode ter o MP4 1080p.
    if (!sources.some((s) => /\.mp4(\?|$)/i.test(s[0]))) {
      try {
        const htmlReply = await fetchHtml(frame, { referer: httpReferer, name: 'O player', accept: 'text/html', timeoutMs: 12_000 });
        await consumeHtml(frame, htmlReply, referer, httpReferer);
      } catch {}
    }
  }
  // Layout com "protetor": os players não estão no HTML do episódio; o link do
  // protetor (admin-ajax → bridge → timer → player.php) revela os iframes.
  const access = protectorAccess(page, epUrl);
  if (access) {
    progress?.('Passando pelo protetor do site…');
    const pages = await Promise.all(access.nums.map((num) => protectorProtect(epUrl, access, num, progress)));
    progress?.('Abrindo os players do site…');
    const players = await Promise.all(pages.filter(Boolean).map((p) => protectorPlayerReply(p)));
    for (const pl of players) {
      if (!pl) continue;
      await consumeReply(pl.url, pl.reply, pl.referer, pl.referer);
    }
  }
  const frames = iframeSrcs(page, epUrl);
  if (frames.length && !dmIds.length) progress?.('Abrindo os players do site…');
  for (const frame of frames.slice(0, 8)) {
    if (dailymotionIds(frame, epUrl).length) { addDmHtml(frame); continue; }
    const meus = meusPlayerVideo(frame);
    if (meus) {
      let got = false;
      try {
        const api = `${meus.origin}/posts/get-video.php?episode_number=${meus.episode}&season_number=${meus.season}&tmdb=${meus.tmdb}`;
        const reply = await fetchHtml(api, { referer: frame, name: 'O player', accept: 'application/json', timeoutMs: 12_000 });
        const vu = JSON.parse(reply)?.videoUrl;
        if (typeof vu === 'string' && /blogger\.com\/video\.g/i.test(vu)) { add([[await bloggerStream(vu, epUrl), null]], frame); got = true; }
        else if (typeof vu === 'string' && isMediaUrl(vu)) { add([[vu, null]], frame); got = true; }
        else if (Array.isArray(vu)) { add(playerSourcesFromJson(JSON.stringify(vu)), frame); got = true; }
      } catch {}
      if (got) continue;
    }
    let reply = null;
    try { reply = await fetchHtml(frame, { referer: epUrl, name: 'O player', accept: 'application/json', timeoutMs: 12_000 }); } catch {}
    if (reply != null) await consumeReply(frame, reply, frame, epUrl);
  }
  for (const id of dmIds) {
    const dm = await dailymotionCandidate(id, verify);
    if (!dm || candidates.some((c) => c.url === dm.url)) continue;
    candidates.push({ url: dm.url, referer: 'https://www.dailymotion.com/', rank: 0, hls: true, order: order++, dm: true, captions: dm.captions });
  }
  add(playerSourcesFromHtml(page), epUrl);
  candidates.sort((a, b) => b.rank - a.rank || (a.hls - b.hls) || a.order - b.order);
  for (const c of candidates) {
    if (verify && !c.dm && !(await streamOk(c.url, c.referer))) continue;
    const raw = c.dm ? (c.captions ?? []) : captions;
    const caps = [...new Map(raw.map((x) => [x.url, x])).values()];
    const pt = caps.find((x) => x.language === 'pt');
    return {
      url: c.url, referer: c.referer,
      needsReferer: verify && !c.dm && !(await streamOk(c.url, null)),
      captions: caps.length ? caps : null, subtitle: pt?.url ?? null,
    };
  }
  return null;
}

export async function embedStreamFromPage(epUrl, verify, progress = null) {
  return (await embedStream(epUrl, verify, progress))?.url ?? null;
}

async function embedEpisodes(pageUrl) {
  const u = new URL(pageUrl);
  const html = await fetchHtml(pageUrl, { name: 'O site' });
  const byId = new Map();
  const add = (h) => { for (const e of parseDooPlayEpisodes(h, u.origin)) if (!byId.has(e.id)) byId.set(e.id, e); };
  add(html);
  // Listas paginadas (Gogoanime &c.): /page/N da mesma categoria, até 25 páginas.
  const base = u.pathname.replace(/\/page\/\d+\/?$/, '/');
  const pages = [...new Set([...html.matchAll(/href=["']([^"']+)["']/gi)].map((m) => {
    try {
      const p = new URL(m[1].replace(/&amp;/g, '&'), u.origin);
      return p.origin === u.origin && p.pathname.startsWith(base + 'page/') ? +/\/page\/(\d+)/.exec(p.pathname)[1] : null;
    } catch { return null; }
  }).filter((n) => n > 1))].sort((a, b) => a - b).slice(0, 25);
  for (const p of pages) { try { add(await fetchHtml(`${u.origin}${base}page/${p}/`, { name: 'O site' })); } catch {} }
  const episodes = [...byId.values()].sort((a, b) => a.season - b.season || a.number - b.number);
  if (!episodes.length) throw new Error('Não achei episódios nessa página.');
  const t = /<title>\s*Assistir\s+(.+?)(?:\s+Todos os Epis[oó]dios)?\s+Online\b/i.exec(html);
  let title = t ? t[1].trim() : pageTitle(html, 'Anime');
  const sn = siteName(html, '');
  if (sn) title = title.replace(new RegExp(`\\s*[-–|]\\s*${sn.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}\\s*$`, 'i'), '').trim();
  title = title.replace(/\s+Archives$/i, '').trim(); // "Re:Monster Archives" (Gogoanime)
  return { title: title || 'Anime', episodes };
}

// ---------- Sites suportados: agentes de avaliação ----------
// Cada agente tenta um caminho conhecido até o vídeo (lista WordPress + Blogger,
// links diretos de arquivo, ou o próprio link). Confirmou o acesso aos episódios?
// O site entra sozinho em sites.json e passa a resolver como os nativos. Os
// nativos (AnimeFire &c.) têm resolvedor próprio e não se cadastram.
const BUILTIN_SITES = [
  { host: 'animefire.one', name: 'AnimeFire', kind: 'api', langs: ['pt-BR'] },
  { host: 'animesonlinecc.to', name: 'AnimesOnline', kind: 'wp', langs: ['pt-BR'] },
  { host: 'animesonline.cloud', name: 'AnimesOnline.cloud', kind: 'wp', langs: ['pt-BR'] },
  { host: 'infinitefansub.com', name: 'Infinite Fansub', kind: 'direct', langs: ['pt-BR'] },
  { host: 'topanimes.org', name: 'TopAnimes', kind: 'tap', langs: ['pt-BR'] },
  { host: 'animesdigital.org', name: 'AnimesDigital', kind: 'ad', langs: ['pt-BR'] },
];

// Sites que já avaliamos ao vivo e aprovamos: entram na loja na primeira abertura
// e podem ser testados/removidos como os que os agentes cadastram sozinhos.
const SEED_SITES = [
  { host: 'gogoanime.by', name: 'Gogoanime', kind: 'players', origin: 'https://gogoanime.by', sample: 'https://gogoanime.by/category/remonster/', episodes: 10, langs: ['en'] },
  { host: 'animesdrive.cloud', name: 'AnimesDrive', kind: 'players', origin: 'https://animesdrive.cloud', sample: 'https://animesdrive.cloud/anime/black-clover', episodes: 171, langs: ['pt-BR'] },
  { host: 'animeq.cloud', name: 'AnimeQ', kind: 'players', origin: 'https://animeq.cloud', sample: 'https://animeq.cloud/anime/one-piece', episodes: 1193, langs: ['pt-BR'] },
  { host: 'anitaku.io', name: 'Anitaku', kind: 'players', origin: 'https://anitaku.io', sample: 'https://anitaku.io/series/black-clover-season-2/', episodes: 14, langs: ['en'] },
  { host: 'luciferdonghua.in', name: 'Lucifer Donghua', kind: 'players', origin: 'https://luciferdonghua.in', sample: 'https://luciferdonghua.in/anime/lingwu-continent-2024/', episodes: 239, langs: ['en'] },
  { host: 'misterdonghua.com', name: 'Mister Donghua', kind: 'players', origin: 'https://misterdonghua.com', sample: 'https://misterdonghua.com/anime/one-slash-to-the-heavens-gu-an-2026/', episodes: 23, langs: ['en'] },
  { host: 'animexin.dev', name: 'AnimeXin', kind: 'players', origin: 'https://animexin.dev', sample: 'https://animexin.dev/anime/supreme-god-emperor/', episodes: 658, langs: ['en'] },
  { host: 'donghuastream.org', name: 'DonghuaStream', kind: 'players', origin: 'https://donghuastream.org', sample: 'https://donghuastream.org/anime/slay-the-gods-season-2/', episodes: 15, langs: ['pt-BR', 'en'] },
  { host: 'donghuanation.com', name: 'DonghuaNation', kind: 'players', origin: 'https://donghuanation.com', sample: 'https://donghuanation.com/anime/absolute-resonance', episodes: 3, langs: ['en'] },
  { host: 'animekhor.org', name: 'AnimeKhor', kind: 'players', origin: 'https://animekhor.org', sample: 'https://animekhor.org/anime/great-journey-of-teenagers-season-4/', episodes: 24, langs: ['en'] },
  { host: 'chikianimation.com', name: 'ChikiAnimation', kind: 'players', origin: 'https://chikianimation.com', sample: 'https://chikianimation.com/anime/protagonist-system-i-become-a-big-shot-in-ancient-times/', episodes: 55, langs: ['en'] },
  { host: 'anime4i.com', name: 'Anime4i', kind: 'players', origin: 'https://anime4i.com', sample: 'https://anime4i.com/anime/absolute-resonance', episodes: 4, langs: ['en'] },
  { host: 'lmanime.com', name: 'LMANIME', kind: 'players', origin: 'https://lmanime.com', sample: 'https://lmanime.com/soul-land-douluo-dalu-season-2-temporary/', episodes: 136, langs: ['en'] },
  { host: 'meusanimes.blog', name: 'Meus Animes', kind: 'players', origin: 'https://meusanimes.blog', sample: 'https://meusanimes.blog/a/owari-no-seraph/', episodes: 24, langs: ['pt-BR'] },
];

export const normalHost = (host) => host.toLowerCase().replace(/^www\./, '');

// Idiomas do site: atributo lang/og:locale e palavras típicas de cada língua.
export function detectLangs(html) {
  const h = html.toLowerCase();
  const attr = /<html[^>]*\slang=["']?([a-z][a-z-]*)/.exec(h)?.[1] ?? '';
  const locale = /og:locale["']\s+content=["']([a-z_]+)/.exec(h)?.[1] ?? '';
  const langs = [];
  if (attr.startsWith('pt') || locale.startsWith('pt') || /legendado|dublado|portugu[eê]s|\bpt-br\b/.test(h)) langs.push('pt-BR');
  if (attr.startsWith('en') || locale.startsWith('en') || /\bsubbed\b|\bdubbed\b|english (?:sub|dub)/.test(h)) langs.push('en');
  return langs;
}

export class SiteStore {
  constructor(file = null) {
    this.file = file;
    let saved = {};
    if (file) { try { saved = JSON.parse(fs.readFileSync(file, 'utf8')); } catch {} }
    this.items = Array.isArray(saved.sites) ? saved.sites : [];
    this.removed = Array.isArray(saved.removed) ? saved.removed : [];
    for (const seed of SEED_SITES) {
      if (this.forHost(seed.host) || this.removed.includes(seed.host)) continue;
      this.items.push({ ...seed, ok: true, addedAt: Date.now(), lastCheck: Date.now() });
    }
    this.save();
  }
  save() { if (this.file) try { saveJson(this.file, { sites: this.items, removed: this.removed }); } catch {} }
  forHost(host) { return this.items.find((s) => s.host === normalHost(host)) ?? null; }
  upsert(host, name, kind, origin, sample, episodes, langs = []) {
    host = normalHost(host);
    let s = this.forHost(host);
    if (!s) { s = { host, addedAt: Date.now() }; this.items.push(s); }
    Object.assign(s, { name, kind, origin, sample, episodes, langs, ok: true, lastCheck: Date.now() });
    this.save();
    return s;
  }
  mark(host, ok) { const s = this.forHost(host); if (s) { s.ok = ok; s.lastCheck = Date.now(); this.save(); } }
  remove(host) {
    host = normalHost(host);
    this.items = this.items.filter((s) => s.host !== host);
    if (!this.removed.includes(host)) this.removed.push(host); // não ressuscita do catálogo
    this.save();
  }
  publicList() {
    return [
      ...BUILTIN_SITES.map((b) => ({ ...b, builtin: true, ok: true, episodes: null, lastCheck: null })),
      ...[...this.items].sort((a, b) => b.addedAt - a.addedAt).map((s) => ({ host: s.host, name: s.name, kind: s.kind, langs: s.langs ?? [], builtin: false, ok: s.ok, episodes: s.episodes, lastCheck: s.lastCheck })),
    ];
  }
}

export function isDirectVideo(url) {
  const u = new URL(url);
  return /^(www\.)?od\.lk$/.test(u.hostname) || /\.(mp4|m4v|mkv|webm|mov|avi|ts|m3u8|mpd)$/i.test(u.pathname);
}

export function parseDirectLinks(html, origin) {
  const found = [];
  const seen = new Set();
  for (const m of html.matchAll(/<a\b[^>]*href=["']([^"']+)["'][^>]*>([\s\S]*?)<\/a>/gi)) {
    let href;
    try { href = new URL(m[1], origin).href; } catch { continue; }
    if (!isDirectVideo(href) || seen.has(href)) continue;
    seen.add(href);
    const text = m[2].replace(/<[^>]*>/g, ' ').trim();
    const nm = /(?<![a-z])(?:episodio|episode|ep)[-_. ]?(\d+)/i.exec(href) ?? /\d+/.exec(text);
    const title = text.replace(/^epis[oó]dio\s+\d+\s*[-–:]?\s*/i, '').trim() || null;
    found.push({ id: href, season: 1, number: nm ? +(nm[1] ?? nm[0]) : found.length + 1, title });
  }
  return found;
}

async function directEpisodes(name, pageUrl) {
  const html = await fetchHtml(pageUrl, { name });
  const episodes = parseDirectLinks(html, new URL(pageUrl).origin);
  if (!episodes.length) throw new Error(`Não achei links de vídeo nessa página no ${name}.`);
  return { title: pageTitle(html, name), episodes };
}

// Confere que o vídeo abre de verdade: pede só o primeiro pedaço (Range) e lê o
// suficiente pra saber que veio vídeo (ou uma playlist HLS válida).
export async function streamOk(url, referer) {
  try {
    const res = await fetch(url, {
      headers: { 'User-Agent': BROWSER_UA, Range: 'bytes=0-262143', 'Sec-Fetch-Dest': 'video', 'Sec-Fetch-Mode': 'no-cors', ...(referer ? { Referer: referer } : {}) },
      signal: AbortSignal.timeout(12_000),
    });
    if (res.status !== 200 && res.status !== 206) { res.body?.cancel().catch(() => {}); return false; }
    const playlist = /\.m3u8($|\?)/i.test(url) || /mpegurl/i.test(res.headers.get('content-type') ?? '');
    const reader = res.body?.getReader();
    if (!reader) return false;
    const { value, done } = await reader.read();
    reader.cancel().catch(() => {});
    if (done || !value?.length) return false;
    return !playlist || Buffer.from(value).toString('utf8').includes('#EXTM3U');
  } catch { return false; }
}

function siteName(html, host) {
  const raw = (html.match(/<meta property="og:site_name" content="([^"]*)"/) || [])[1]?.trim() || host;
  return raw.replace(/&amp;/g, '&').replace(/&quot;/g, '"').replace(/&#0?39;/g, "'").replace(/&lt;/g, '<').replace(/&gt;/g, '>');
}

// Página inicial do navegador embutido ("Navegar"): cartões dos sites suportados.
// É servida em /browse e não precisa de senha (não expõe nada além dos hosts).
export function browseHome(sites, en = false) {
  const esc = (s) => String(s ?? '').replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;').replace(/"/g, '&quot;');
  const cards = (sites ?? []).filter((s) => s?.host).map((s) => {
    const langs = Array.isArray(s.langs) ? s.langs.filter(Boolean).join(' + ') : '';
    return `<a href="https://${esc(s.host)}/"><strong>${esc(s.name ?? s.host)}</strong><span>${esc(s.host + (langs ? ' · ' + langs : ''))}</span></a>`;
  }).join('\n');
  const page = en ? BROWSE_TEMPLATE.replace('lang="pt-BR"', 'lang="en"').replace('Navegar nos sites', 'Browse the sites').replace(BROWSE_HINT, BROWSE_HINT_EN) : BROWSE_TEMPLATE;
  return page.replace('<!--cards-->', () => cards);
}
const BROWSE_HINT = 'Abra um site, ache o anime e, na página do episódio, clique em <strong>Usar este link</strong> na barra de cima. O Senpai Cast reconhece o link e continua dali. Para um site novo, digite o endereço na barra de cima.';
const BROWSE_HINT_EN = 'Open a site, find the anime and, on the episode page, click <strong>Use this link</strong> in the bar above. Senpai Cast recognizes the link and takes it from there. For a new site, type the address in the bar above.';
const BROWSE_TEMPLATE = `<!doctype html>
<html lang="pt-BR"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Sites — Senpai Cast</title>
<style>
:root{color-scheme:dark}
*{box-sizing:border-box}
body{margin:0;padding:28px clamp(16px,4vw,48px);background:#10151c;color:#e8edf4;font:15px/1.5 "Segoe UI",system-ui,sans-serif}
h1{margin:0 0 6px;font-size:22px}
p.hint{margin:0 0 22px;color:#93a1b5;max-width:72ch}
.grid{display:grid;grid-template-columns:repeat(auto-fill,minmax(230px,1fr));gap:12px}
a{display:flex;flex-direction:column;gap:2px;padding:14px 16px;border:1px solid #2a3442;border-radius:12px;background:#161d27;color:inherit;text-decoration:none}
a:hover,a:focus-visible{border-color:#4c8dff;background:#1b2533;outline:none}
a strong{font-size:15px}
a span{font-size:12px;color:#93a1b5}
</style></head>
<body>
<h1>Navegar nos sites</h1>
<p class="hint">${BROWSE_HINT}</p>
<div class="grid">
<!--cards--></div>
</body></html>`;


export async function probeSite(url, sites, progress = null) {
  const report = [];
  const u = new URL(url);
  const host = normalHost(u.hostname);
  const builtin = BUILTIN_SITES.find((b) => b.host === host);
  if (builtin) {
    report.push({ agent: 'native', name: builtin.name, ok: true, detail: 'Já é suportado pelo Senpai Cast.' });
    return { ok: true, site: null, report };
  }
  if (isDirectVideo(url)) {
    const ok = await streamOk(url, null);
    report.push({ agent: 'file', name: 'Arquivo de vídeo', ok, detail: ok ? 'É um link de vídeo direto; já funciona sem cadastro.' : 'O link não abriu (bloqueado ou fora do ar).' });
    return { ok, site: null, report };
  }
  let html;
  try { html = await fetchHtml(url, { name: 'O site' }); }
  catch (e) {
    report.push({ agent: 'page', name: 'Página', ok: false, detail: e.message });
    sites.mark(host, false);
    return { ok: false, site: null, report };
  }
  const origin = u.origin;
  const frameRe = /<iframe[^>]*src=["']([^"']*blogger\.com\/video\.g[^"']*)["']/i;

  // Agente WordPress + Blogger: lista de episódios no HTML e vídeo num iframe do Blogger.
  let episodes = parseEpisodes(html, origin);
  if (episodes.length || frameRe.test(html)) {
    try {
      let epUrl, epHtml;
      if (episodes.length) { epUrl = episodes[0].id; epHtml = await fetchHtml(epUrl, { referer: url, name: 'O site' }); }
      else {
        epUrl = url; epHtml = html;
        episodes = [{ id: url, season: 1, number: +(/-episodio-(\d+)/i.exec(u.pathname)?.[1] ?? 1), title: null }];
      }
      const frame = frameRe.exec(epHtml)?.[1];
      if (!frame) throw new Error('Não achei o vídeo do Blogger no episódio.');
      const stream = await bloggerStream(frame, epUrl);
      if (!(await streamOk(stream, epUrl))) throw new Error('Achei os episódios, mas o vídeo não abriu (bloqueado ou fora do ar).');
      const site = sites.upsert(host, siteName(html, host), 'wp', origin, url, episodes.length, detectLangs(html));
      report.push({ agent: 'wp', name: 'WordPress + Blogger', ok: true, detail: `${episodes.length} ${episodes.length === 1 ? 'episódio' : 'episódios'}; o vídeo do 1º abre direto.` });
      return { ok: true, site, report };
    } catch (e) { report.push({ agent: 'wp', name: 'WordPress + Blogger', ok: false, detail: e.message }); }
  } else report.push({ agent: 'wp', name: 'WordPress + Blogger', ok: false, detail: 'Não achei lista de episódios nem vídeo do Blogger nesta página.' });

  // Agente de links diretos: a página lista arquivos de vídeo (ou od.lk).
  const links = parseDirectLinks(html, origin);
  if (links.length) {
    try {
      if (!(await streamOk(links[0].id, url))) throw new Error('Achei links de vídeo, mas o primeiro não abriu (bloqueado ou fora do ar).');
      const site = sites.upsert(host, siteName(html, host), 'direct', origin, url, links.length, detectLangs(html));
      report.push({ agent: 'direct', name: 'Links diretos', ok: true, detail: `${links.length} ${links.length === 1 ? 'link de vídeo' : 'links de vídeo'}; o primeiro abre direto.` });
      return { ok: true, site, report };
    } catch (e) { report.push({ agent: 'direct', name: 'Links diretos', ok: false, detail: e.message }); }
  } else report.push({ agent: 'direct', name: 'Links diretos', ok: false, detail: 'Não achei links de vídeo nesta página.' });

  // Agente de players do site: lista DooPlay e iframes que entregam o vídeo
  // (JSON com mídias ou HTML de jwplayer/Playerjs). Testa cada candidato até
  // um abrir de verdade — players com CDN bloqueada são pulados.
  const listed = parseDooPlayEpisodes(html, origin);
  const epLike = isEpisodeLikeUrl(url) || /id=["']source-player-\d+["']/i.test(html) || !!protectorAccess(html, url);
  if (epLike || listed.length) {
    try {
      // Episódios antigos às vezes saem do ar: testa o 1º, o último e o do meio.
      const samples = epLike ? [url] : [...new Set([listed[0].id, listed.at(-1).id, listed[Math.floor(listed.length / 2)].id])];
      let stream = null;
      for (const sampleEp of samples) { stream = await embedStreamFromPage(sampleEp, true, progress); if (stream) break; }
      if (!stream) throw new Error(epLike
        ? 'Achei players nesta página, mas nenhum vídeo abriu (bloqueado ou fora do ar).'
        : 'Achei a lista de episódios, mas nenhum vídeo de amostra abriu (bloqueado ou fora do ar).');
      const count = !epLike && listed.length ? listed.length : 1;
      const site = sites.upsert(host, siteName(html, host), 'players', origin, url, count, detectLangs(html));
      report.push({ agent: 'players', name: 'Players do site', ok: true, detail: `${count} ${count === 1 ? 'episódio' : 'episódios'}; o vídeo abre direto (HLS/MP4).` });
      return { ok: true, site, report };
    } catch (e) { report.push({ agent: 'players', name: 'Players do site', ok: false, detail: e.message }); }
  } else report.push({ agent: 'players', name: 'Players do site', ok: false, detail: 'Não achei lista de episódios nem players nesta página.' });

  sites.mark(host, false);
  return { ok: false, site: null, report };
}

// ---------- Anime4K (melhoria de imagem) ----------
// A TV não roda shaders, então o PC transcodifica o vídeo com os shaders do
// Anime4K na GPU (Vulkan/libplacebo) e re-encode em H.264 num HLS completo,
// que o Castor entrega pra TV. O Castor lê a fonte à frente do playback, então
// gerar sob demanda trava: pré-transcodificamos o episódio inteiro (com progresso).
// Para começar antes de terminar, a lista já sai completa e cada pedaço que falta
// segura a resposta até ficar pronto; assim o Castor e o player esperam sem travar.
// Os shaders (licença MIT) ficam em ./anime4k.
// A TV (DLNA) aceita h264 até nível 4.2 (~1080p); acima disso o Castor re-encode.
// Limitamos a saída a 1080p pra entregar direto, sem transcode duplo.
// Gravação em H.264 da mais rápida para a que roda em qualquer PC: NVIDIA, AMD, processador.
const ENCODERS = [
  ['-c:v', 'h264_nvenc', '-preset', 'p4', '-cq', '23', '-profile:v', 'high', '-forced-idr', '1'],
  ['-c:v', 'h264_amf', '-usage', 'transcoding', '-quality', 'balanced', '-rc', 'cqp', '-qp_i', '21', '-qp_p', '23', '-qp_b', '25', '-profile:v', 'high', '-forced_idr', '1'],
  ['-c:v', 'libx264', '-preset', 'veryfast', '-crf', '21', '-profile:v', 'high', '-forced-idr', '1'],
];

export function parseGpu(log) {
  const [, name, type] = /Device \d+ selected: (.+) \((\w+)\) \(0x/.exec(log) ?? [];
  return type === 'software' ? null : name ?? 'modelo não identificado';
}

export const SEGMENT = 4; // segundos de cada pedaço do HLS
// Começa com pelo menos 30 s prontos e só se o resto terminar com 20% de sobra antes do fim do episódio.
export function canStart(duration, made, elapsed) {
  return !!duration && made >= 30 && (duration - made) / (made / elapsed) <= duration * 0.8;
}
// O último pedaço da lista leva junto o que sobrar, porque a duração informada pela fonte não é exata.
const segmentCount = (duration) => Math.max(1, Math.floor(duration / SEGMENT));
export function livePlaylist(duration) {
  const n = segmentCount(duration);
  const segs = Array.from({ length: n }, (_, i) => `#EXTINF:${(i < n - 1 ? SEGMENT : duration - i * SEGMENT).toFixed(3)},\nseg${String(i).padStart(5, '0')}.ts\n`);
  return `#EXTM3U\n#EXT-X-VERSION:6\n#EXT-X-TARGETDURATION:${SEGMENT * 2}\n#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-INDEPENDENT-SEGMENTS\n${segs.join('')}#EXT-X-ENDLIST\n`;
}

// Segundos que faltam, pelo ritmo até aqui; null enquanto não dá para saber.
const eta = (x) => x.progress > 0 && x.startedAt ? Math.round((Date.now() - x.startedAt) / 1000 * (100 - x.progress) / x.progress) : null;

// Separa as imagens JPEG que o ffmpeg manda coladas uma na outra.
export async function* jpegs(stream) {
  let buf = Buffer.alloc(0);
  for await (const d of stream) {
    buf = Buffer.concat([buf, d]);
    for (let i; (i = buf.indexOf('ffd9ffd8', 0, 'hex')) >= 0; buf = buf.subarray(i + 2)) yield buf.subarray(0, i + 2);
  }
  if (buf.length) yield buf;
}

const ESRGAN_URL = 'https://github.com/xinntao/Real-ESRGAN/releases/download/v0.2.5.0/realesrgan-ncnn-vulkan-20220424-windows.zip';
const ESRGAN_SHA = 'abc02804e17982a3be33675e4d471e91ea374e65b70167abc09e31acb412802d';
const ESRGAN_FRAMES = 240; // por vez: o programa demora 1 s para abrir, e as imagens ocupam disco

function run(exe, args, opts = {}) {
  return new Promise((resolve) => {
    const p = spawn(exe, args, { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'], ...opts });
    let err = '';
    p.stderr.on('data', (d) => { err = (err + d).slice(-4000); });
    p.on('error', (e) => resolve({ code: -1, err: e.message }));
    p.on('close', (code) => resolve({ code, err }));
    opts.onProc?.(p);
  });
}

// Desiste de site mudo: 20 s sem conectar ou 1 min quase sem receber nada.
const CURL = ['-sL', '--fail', '--retry', '3', '--connect-timeout', '20', '--speed-limit', '1000', '--speed-time', '60'];

export class Enhancer {
  constructor({ port = PORT, ffmpeg = toolBin('ffmpeg'), ffprobe = toolBin('ffprobe'), shaderDir = path.join(path.dirname(fileURLToPath(import.meta.url)), 'anime4k'), cacheDir = path.join(path.dirname(fileURLToPath(import.meta.url)), '.cache') } = {}) {
    this.port = port;
    this.ffmpeg = ffmpeg;
    this.ffprobe = ffprobe;
    this.cacheDir = cacheDir;
    const read = (f) => fs.readFileSync(path.join(shaderDir, f), 'utf8');
    this.shaders = {
      clamp: read('Anime4K_Clamp_Highlights.glsl'),
      upscale: read('Anime4K_Upscale_CNN_x2_M.glsl'),
      restoreA: read('Anime4K_Restore_CNN_M.glsl'),
      restoreB: read('Anime4K_Restore_CNN_Soft_M.glsl'),
      denoiseC: read('Anime4K_Upscale_Denoise_CNN_x2_M.glsl'),
      denoiseS: read('Anime4K_Upscale_Denoise_CNN_x2_S.glsl'),
    };
    this.sessions = new Map();
    this.sizes = new Map(); // tamanho de cada episódio do cache
    this.current = null;
    this.hardware = null; // só se sabe depois da primeira melhoria
  }
  // Grava meio segundo de teste: o ffmpeg lista os encoders mesmo sem a placa.
  canEncode(encoder) {
    return new Promise((resolve) => {
      const p = spawn(this.ffmpeg, ['-hide_banner', '-loglevel', 'error', '-nostdin', '-f', 'lavfi', '-i', 'color=s=1280x720:r=24:d=0.5', '-pix_fmt', 'yuv420p', ...encoder, '-f', 'null', '-'], { windowsHide: true, stdio: 'ignore', timeout: 15_000 });
      p.on('error', () => resolve(false));
      p.on('close', (code) => resolve(code === 0));
    });
  }
  // Testa uma vez por execução; o processador é o último e dispensa teste.
  encoder() {
    return this.encoderPick ??= (async () => {
      const gpu = this.gpuName();
      let pick = ENCODERS.at(-1);
      for (const e of ENCODERS.slice(0, -1)) if (await this.canEncode(e)) { pick = e; break; }
      this.hardware = { gpu: await gpu, encoder: pick[1] };
      return pick;
    })();
  }
  // A placa em que o Vulkan roda os filtros; null se ele só achou o processador.
  gpuName() {
    return new Promise((resolve) => {
      const p = spawn(this.ffmpeg, ['-hide_banner', '-v', 'verbose', '-nostdin', '-init_hw_device', 'vulkan=vk', '-f', 'lavfi', '-i', 'color=s=64x64:d=0.05', '-f', 'null', '-'], { windowsHide: true, stdio: ['ignore', 'ignore', 'pipe'], timeout: 15_000 });
      let log = '';
      p.stderr.on('data', (d) => { log += d; });
      p.on('error', () => resolve(parseGpu('')));
      p.on('close', () => resolve(parseGpu(log)));
    });
  }
  // A cadeia do Anime4K é calibrada pela resolução da fonte: ≥900p restaura
  // linhas, ≥600p suaviza, abaixo disso faz denoise+upscale (fonte bem comprimida).
  // O modo rápido usa a CNN pequena (S) num passe só: bem mais veloz, menos qualidade.
  // O rótulo mostra a resolução da fonte (ex.: 720p), não um código de modo.
  modeLabel(height, fast) {
    const h = height ?? 720;
    return fast ? `${h}p · rápido` : `${h}p`;
  }
  chainFor(height, fast) {
    const s = this.shaders;
    const mode = this.modeLabel(height, fast);
    const h = height ?? 720;
    if (fast) return { mode, shader: [s.clamp, s.denoiseS].join('\n') };
    if (h >= 900) return { mode, shader: [s.clamp, s.restoreA, s.upscale].join('\n') };
    if (h >= 600) return { mode, shader: [s.clamp, s.restoreB, s.upscale].join('\n') };
    return { mode, shader: [s.clamp, s.denoiseC].join('\n') };
  }
  // Upscale multipasse pra arquivo local (sem o teto de 1080p da TV): cada passe
  // do Anime4K dobra a resolução até alcançar o alvo (1080/1440/2160). O 1º passe
  // restaura as linhas; os seguintes só upsam. Sem limite de nível h264 — é pra PC.
  label(height, fast, targetH = 1080, engine) {
    if (engine === 'none') return `${height ?? 720}p → ${Math.min(height ?? 720, targetH)}p · com legenda`;
    return `${height ?? 720}p → ${targetH}p${engine === 'esrgan' ? ' · Real-ESRGAN' : fast ? ' · rápido' : ''}`;
  }
  localUpscale(height, fast, targetH) {
    const srcH = height ?? 720;
    const capW = Math.round(targetH * 16 / 9);
    const passes = Math.min(3, Math.max(1, Math.ceil(Math.log2(targetH / srcH))));
    const p1 = this.chainFor(height, fast).shader;
    const up = [this.shaders.clamp, this.shaders.upscale].join('\n');
    const lp = (sh) => `libplacebo=w='min(iw*2,${capW})':h='min(ih*2,${targetH})':force_original_aspect_ratio=decrease:custom_shader_path=${sh}:format=yuv420p`;
    let vf = 'hwupload,' + lp('p1.glsl');
    for (let i = 1; i < passes; i++) vf += ',' + lp('up.glsl');
    vf += ',hwdownload,format=yuv420p';
    return { vf, passes, shaders: { 'p1.glsl': p1, 'up.glsl': up }, mode: this.label(height, fast, targetH) };
  }
  // O AnimeFire entrega HLS disfarçado de .jpg (master e segmentos fMP4). O
  // ffmpeg precisa de -f hls e liberar as extensões/picky pra ler; sem isso ele
  // não acha vídeo. Essas opções só valem pra HLS (quebrariam MP4/MKV direto).
  sourceOptions(referer, hls) {
    if (!hls) return ['-protocol_whitelist', 'file,http,https,tcp,tls,crypto'];
    return [
      '-user_agent', BROWSER_UA,
      // CDNs de player (Akamai do TopAnimes) exigem Sec-Fetch-Dest + Sec-Fetch-Mode além do Referer.
      '-headers', `Sec-Fetch-Dest: video\r\nSec-Fetch-Mode: no-cors\r\n${referer ? `Referer: ${referer}\r\n` : ''}`,
      '-protocol_whitelist', 'file,http,https,tcp,tls,crypto',
      // -reconnect_streamed reconecta no EOF normal da playlist; fontes que
      // ignoram Range (ex. akumast.net) devolvem tudo de novo → loop infinito.
      '-reconnect', '1', '-reconnect_on_network_error', '1', '-reconnect_delay_max', '5',
      '-rw_timeout', '30000000', // site que para de mandar no meio não segura a fila para sempre
      '-f', 'hls', '-allowed_extensions', 'ALL', '-allowed_segment_extensions', 'ALL', '-extension_picky', '0',
    ];
  }
  // Fontes progressivas (MKV/MP4 remoto) são lidas no ritmo do transcode, e o
  // servidor (ex. OpenDrive) derruba a conexão lenta no meio → episódio parcial.
  // Baixamos o arquivo inteiro primeiro (rápido) e transcodificamos do local.
  async downloadSource(url, referer) {
    const local = path.join(os.tmpdir(), `senpaicast-src-${randomBytes(6).toString('hex')}.bin`);
    const args = [...CURL, '--retry-delay', '2', '-A', BROWSER_UA, '-H', 'Sec-Fetch-Dest: video', '-H', 'Sec-Fetch-Mode: no-cors',
      ...(referer ? ['-e', referer] : []), '-o', local, url];
    const code = await new Promise((resolve) => {
      const p = spawn('curl', args, { windowsHide: true });
      p.on('error', () => resolve(-1));
      p.on('close', resolve);
    });
    if (code !== 0 || !fs.existsSync(local)) { try { fs.unlinkSync(local); } catch {} return null; }
    return local;
  }
  // Um master HLS tem várias qualidades; o ffmpeg pegaria a primeira (pior).
  // Escolhemos a variante de maior resolução e passamos a playlist dela direto.
  async bestVariant(masterUrl, referer) {
    let text;
    try {
      const res = await fetch(masterUrl, { headers: { 'User-Agent': BROWSER_UA, 'Sec-Fetch-Dest': 'video', 'Sec-Fetch-Mode': 'no-cors', ...(referer ? { Referer: referer } : {}) }, signal: AbortSignal.timeout(15_000) });
      text = await res.text();
    } catch { return masterUrl; }
    if (!text.includes('#EXT-X-STREAM-INF')) return masterUrl;
    let best = null, bestScore = -1, score = null;
    for (const line of text.split(/\r?\n/)) {
      if (line.startsWith('#EXT-X-STREAM-INF')) {
        const res = /RESOLUTION=(\d+)x(\d+)/.exec(line);
        score = res ? +res[1] * +res[2] : +(/BANDWIDTH=(\d+)/.exec(line)?.[1] ?? 0);
      } else if (line.trim() && !line.startsWith('#') && score != null) {
        if (score > bestScore) { bestScore = score; best = line.trim(); }
        score = null;
      }
    }
    return best ? new URL(best, masterUrl).href : masterUrl;
  }
  async probe(sourceUrl, referer, hls) {
    const args = ['-v', 'error', ...this.sourceOptions(referer, hls),
      '-show_entries', 'stream=index,codec_type,codec_name,width,height,avg_frame_rate,r_frame_rate,color_space:stream_tags=language:format=duration', '-of', 'json', sourceUrl];
    const out = await new Promise((resolve, reject) => {
      const p = spawn(this.ffprobe, args, { windowsHide: true });
      let so = '', se = '';
      const timer = setTimeout(() => { p.kill(); reject(new Error('timeout')); }, 20_000);
      p.stdout.on('data', (d) => { so += d; });
      p.stderr.on('data', (d) => { se += d; });
      p.on('error', (e) => { clearTimeout(timer); reject(e); });
      p.on('close', (code) => { clearTimeout(timer); code === 0 ? resolve(so) : reject(new Error(se)); });
    });
    let data = {};
    try { data = JSON.parse(out); } catch {}
    const streams = data.streams ?? [];
    const d = parseFloat(data.format?.duration);
    const video = streams.find((s) => s.codec_type === 'video');
    const h = parseInt(video?.height, 10);
    const subs = streams.filter((s) => s.codec_type === 'subtitle' && /^(ass|ssa|subrip|srt|mov_text|webvtt)$/i.test(s.codec_name ?? ''));
    const sub = subs.find((s) => /^(por|pt|pob|pt-br)$/i.test(s.tags?.language ?? '')) ?? subs[0];
    return {
      duration: Number.isFinite(d) && d > 0 ? d : null,
      height: Number.isFinite(h) && h > 0 ? h : null,
      lines: h > 0 ? Math.max(h, Math.round((video.width || 0) * 9 / 16)) : null, // 1920x800, de cinema, também é 1080p
      subtitle: sub ? sub.index : null,
      fps: [video?.avg_frame_rate, video?.r_frame_rate].find((r) => /^[1-9]\d*\/[1-9]\d*$/.test(r ?? '')) ?? '24000/1001',
      matrix: /^\w+$/.test(video?.color_space ?? '') ? video.color_space : 'unknown',
    };
  }
  // Baixa o programa oficial na primeira vez que alguém escolhe o Real-ESRGAN.
  esrganExe() {
    const dir = path.join(path.dirname(fileURLToPath(import.meta.url)), 'tools', 'realesrgan'), exe = path.join(dir, 'realesrgan-ncnn-vulkan.exe');
    if (fs.existsSync(exe)) return Promise.resolve(exe);
    return this._esrgan ??= (async () => {
      const tmp = `${dir}.novo`, zip = `${dir}.zip`;
      try {
        fs.rmSync(tmp, { recursive: true, force: true });
        fs.mkdirSync(tmp, { recursive: true });
        const got = await run('curl', [...CURL, '-o', zip, ESRGAN_URL]);
        if (got.code !== 0 || createHash('sha256').update(fs.readFileSync(zip)).digest('hex') !== ESRGAN_SHA) throw new Error();
        if ((await run(path.join(process.env.SystemRoot ?? 'C:\\Windows', 'System32', 'tar.exe'), ['-xf', zip, '-C', tmp])).code !== 0) throw new Error();
        fs.renameSync(tmp, dir);
        return exe;
      } catch { throw new Error('Não consegui baixar o Real-ESRGAN. Veja a internet e tente de novo, ou use o Anime4K.'); }
      finally { this._esrgan = null; fs.rmSync(zip, { force: true }); }
    })();
  }
  // Melhora `input` com o método escolhido e grava como `out` manda, dentro de `work`.
  // onProc recebe quem tem o kill(); onProgress, os segundos já gravados.
  async encode({ input, options = [], work, burn = '', height, fps, matrix, fast, targetH = 1080, engine, out, onProc, onProgress }) {
    const encoder = await this.encoder();
    const base = ['-hide_banner', '-loglevel', 'error', '-nostats'], tail = [...encoder, '-c:a', 'aac', '-b:a', '192k', '-ac', '2', ...out];
    const bad = (err) => new Error(`Não consegui melhorar a imagem. ${err.slice(-300)}`.trim());
    if (engine !== 'esrgan') {
      const plain = engine === 'none'; // sem melhoria: só grava a legenda na imagem, que a TV não mostra sozinha
      const { vf, shaders } = plain ? { shaders: {}, vf: `scale=w='min(iw,${Math.round(targetH * 16 / 9)})':h='min(ih,${targetH})':force_original_aspect_ratio=decrease:force_divisible_by=2,format=yuv420p` } : this.localUpscale(height, fast, targetH);
      for (const [name, content] of Object.entries(shaders)) fs.writeFileSync(path.join(work, name), content);
      const args = [...base, '-nostdin', ...options, '-i', input, ...(plain ? [] : ['-init_hw_device', 'vulkan=vk', '-filter_hw_device', 'vk']),
        '-vf', vf + burn, '-map', '0:v:0', '-map', '0:a:0?', ...tail, '-progress', 'pipe:1'];
      const { code, err } = await run(this.ffmpeg, args, { cwd: work, stdio: ['ignore', 'pipe', 'pipe'], onProc: (p) => {
        let buf = '';
        p.stdout.on('data', (d) => {
          const lines = (buf += d).split('\n');
          buf = lines.pop();
          for (const l of lines) { const m = /^out_time_us=(\d+)/.exec(l); if (m) onProgress(+m[1] / 1e6); }
        });
        onProc(p);
      } });
      if (code !== 0) throw bad(err);
      return;
    }
    // Real-ESRGAN: ffmpeg solta as imagens, o programa melhora um lote por vez e outro ffmpeg grava.
    const exe = await this.esrganExe();
    const [n, d] = fps.split('/'), perSecond = n / d;
    const scale = Math.min(4, Math.max(2, Math.ceil(targetH / (height ?? 720))));
    const procs = new Set();
    let killed = false;
    const track = (p) => { procs.add(p); p.on('close', () => procs.delete(p)); if (killed) p.kill(); };
    const kill = () => { killed = true; for (const p of procs) p.kill(); };
    onProc({ kill });
    let dec, frames = 0, tile = ['-t', '1000'], batch = [];
    const reading = run(this.ffmpeg, [...base, '-nostdin', '-i', input, '-map', '0:v:0', '-r', fps, '-fps_mode', 'cfr', '-pix_fmt', 'yuvj420p', '-c:v', 'mjpeg', '-q:v', '2', '-f', 'image2pipe', 'pipe:1'],
      { stdio: ['ignore', 'pipe', 'pipe'], onProc: (p) => { dec = p; track(p); } });
    let enc;
    const writing = run(this.ffmpeg, [...base, '-f', 'image2pipe', '-c:v', 'mjpeg', '-framerate', fps, '-i', 'pipe:0', '-i', input,
      '-vf', `scale=w='min(iw,${Math.round(targetH * 16 / 9)})':h='min(ih,${targetH})':force_original_aspect_ratio=decrease:force_divisible_by=2:flags=lanczos:in_range=full:out_range=tv,format=yuv420p,setparams=colorspace=${matrix}${burn}`,
      '-map', '0:v:0', '-map', '1:a:0?', ...tail], { cwd: work, stdio: ['pipe', 'ignore', 'pipe'], onProc: (p) => { enc = p; track(p); } });
    enc.stdin.on('error', () => {}); // o motivo vem no código de saída
    const src = path.join(work, 'antes'), dst = path.join(work, 'depois');
    const flush = async () => {
      if (!batch.length) return;
      const done = () => fs.readdirSync(dst).length === batch.length;
      let last;
      do {
        for (const x of [src, dst]) { fs.rmSync(x, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); fs.mkdirSync(x); }
        batch.forEach((b, i) => fs.writeFileSync(path.join(src, `${String(i).padStart(4, '0')}.jpg`), b));
        last = await run(exe, ['-i', src, '-o', dst, '-n', 'realesr-animevideov3', '-s', String(scale), '-f', 'jpg', '-j', '2:2:4', ...tile], { onProc: track });
        if (killed) throw new Error('Cancelado.');
        if (last.code === 0 && done() && !/failed/i.test(last.err)) break;
        if (!tile.length) throw bad(last.err);
        tile = []; // faltou memória na placa: deixa o programa escolher blocos menores
      } while (true);
      for (const f of fs.readdirSync(dst).sort()) {
        if (enc.exitCode != null) throw bad((await writing).err);
        if (!enc.stdin.write(fs.readFileSync(path.join(dst, f)))) await Promise.race([once(enc.stdin, 'drain').catch(() => {}), writing]);
      }
      onProgress((frames += batch.length) / perSecond);
      batch = [];
    };
    try {
      for await (const img of jpegs(dec.stdout)) { batch.push(img); if (batch.length === ESRGAN_FRAMES) await flush(); }
      const read = await reading;
      if (read.code !== 0 || !frames && !batch.length) throw bad(read.err);
      await flush();
      enc.stdin.end();
      const { code, err } = await writing;
      if (killed || code !== 0) throw bad(err);
    } finally {
      kill();
      for (const x of [src, dst]) fs.rmSync(x, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 });
    }
  }
  // Fansub (MKV) traz legenda soft + fontes embutidas. Extraímos as duas pra
  // queimar a legenda com o typesetting certo durante o transcode.
  async extractSubtitles(input, referer, hls, dir, index) {
    const args = ['-hide_banner', '-loglevel', 'error', '-nostdin',
      '-dump_attachment:t', '', ...this.sourceOptions(referer, hls), '-i', input,
      '-map', `0:${index}`, '-c:s', 'ass', '-y', 'subs.ass'];
    const code = await new Promise((resolve) => {
      const p = spawn(this.ffmpeg, args, { cwd: dir, windowsHide: true });
      p.on('error', () => resolve(-1));
      p.on('close', resolve);
    });
    return code === 0 && fs.existsSync(path.join(dir, 'subs.ass'));
  }
  // Legenda externa (WebVTT) do site: baixa, converte pra ASS e o transcode queima
  // igual à legenda embutida de MKV (a TV DLNA não renderiza legenda soft).
  async downloadSubtitle(url, dir) {
    try {
      const res = await fetch(url, { headers: { 'User-Agent': BROWSER_UA }, signal: AbortSignal.timeout(20_000) });
      if (!res.ok) return false;
      const text = await res.text();
      if (!/^\s*WEBVTT/i.test(text)) return false;
      fs.writeFileSync(path.join(dir, 'subs.vtt'), text);
    } catch { return false; }
    const code = await new Promise((resolve) => {
      const p = spawn(this.ffmpeg, ['-hide_banner', '-loglevel', 'error', '-nostdin', '-i', 'subs.vtt', '-c:s', 'ass', '-y', 'subs.ass'], { cwd: dir, windowsHide: true });
      p.on('error', () => resolve(-1));
      p.on('close', resolve);
    });
    return code === 0 && fs.existsSync(path.join(dir, 'subs.ass'));
  }
  url(id) { return `http://127.0.0.1:${this.port}/hls/${id}/index.m3u8`; }
  readMeta(dir) {
    try {
      const m = JSON.parse(fs.readFileSync(path.join(dir, 'meta.json'), 'utf8'));
      const pl = path.join(dir, 'index.m3u8');
      if (Number.isFinite(m.duration) && fs.existsSync(pl) && fs.readFileSync(pl, 'utf8').includes('#EXT-X-ENDLIST')) return m;
    } catch {}
    return null;
  }
  async prepare(sourceUrl, { referer, format, queued, fast, quality = 1080, engine, cacheKey, cancelled, subtitle, progress = null } = {}) {
    const id = randomBytes(8).toString('hex');
    if (cacheKey) {
      const dir = path.join(this.cacheDir, cacheKey);
      const meta = this.readMeta(dir);
      if (meta) {
        progress?.('Usando a cópia já melhorada…');
        // Caches antigos guardavam o modo como letra (A/B/C); converte pra altura.
        const height = meta.height ?? { A: 1080, B: 720, C: 480 }[meta.mode];
        const mode = this.label(height, fast, quality, engine);
        const session = { id, dir, proc: null, sourceUrl, mode, phase: 'ready', progress: 100, duration: meta.duration, queued: !!queued, cached: true };
        this.sessions.set(id, session);
        this.current = id;
        const done = Promise.resolve({ id, url: this.url(id), duration: meta.duration, mode });
        return { id, session, started: done, done };
      }
    }
    progress?.('Analisando o vídeo…');
    const hls = format === 'hls' || /\.m3u8($|\?)/i.test(sourceUrl);
    let input = hls ? await this.bestVariant(sourceUrl, referer) : sourceUrl;
    let sourceTmp = null;
    if (!hls && /^https?:/i.test(input)) {
      progress?.('Baixando o vídeo da fonte…');
      sourceTmp = await this.downloadSource(input, referer);
      if (!sourceTmp) throw new Error('Não consegui baixar o vídeo da fonte. Tente de novo.');
      input = sourceTmp;
    }
    const dropSource = () => { if (sourceTmp) { try { fs.unlinkSync(sourceTmp); } catch {} } };
    // shortcut: desistir não interrompe o download da fonte, só o descarta no fim; se pesar na rede, matar o curl.
    const check = () => { if (cancelled?.()) throw new Error('Cancelado.'); };
    let duration, height, lines, fps, matrix, dir, session, burn = '', options = this.sourceOptions(referer, hls);
    let mode;
    try {
      check();
      progress?.('Analisando o vídeo…');
      const info = await this.probe(input, referer, hls);
      ({ duration, height, lines, fps, matrix } = info);
      mode = this.label(lines ?? height, fast, quality, engine);
      await this.encoder();
      check(); // antes de limpar a pasta: outro pedido do mesmo episódio pode estar usando
      // A TV já passa este episódio enquanto ele é melhorado: trabalha em outra pasta para não apagar a dela.
      if (cacheKey && [...this.sessions.values()].some((s) => s.phase === 'transcoding' && s.dir === path.join(this.cacheDir, cacheKey))) cacheKey = null;
      dir = cacheKey ? path.join(this.cacheDir, cacheKey) : fs.mkdtempSync(path.join(os.tmpdir(), 'senpaicast-a4k-'));
      if (cacheKey) { fs.rmSync(dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); fs.mkdirSync(dir, { recursive: true }); }
      session = { id, dir, proc: null, sourceUrl, mode, phase: 'transcoding', progress: 0, startedAt: Date.now(), made: 0, duration, queued: !!queued, cached: !!cacheKey };
      this.sessions.set(id, session);
      this.current = id;
      if (info.subtitle != null && await this.extractSubtitles(input, referer, hls, dir, info.subtitle)) burn = ',subtitles=subs.ass:fontsdir=.';
      else if (subtitle && await this.downloadSubtitle(subtitle, dir)) burn = ',subtitles=subs.ass:fontsdir=.'; // legenda externa do site (WebVTT)
      check();
      progress?.(''); // a partir daqui a barra de progresso da melhoria assume
      if (hls && engine === 'esrgan') { // leva horas: guarda a fonte antes que o link do site vença
        sourceTmp = path.join(os.tmpdir(), `senpaicast-src-${randomBytes(6).toString('hex')}.mkv`);
        const { code, err } = await run(this.ffmpeg, ['-loglevel', 'error', '-nostdin', ...options, '-i', input, '-map', '0:v:0', '-map', '0:a:0?', '-c', 'copy', '-y', sourceTmp], { onProc: (p) => { session.proc = p; } });
        check();
        if (code !== 0) throw new Error(`Não consegui baixar o vídeo da fonte. ${err.slice(-200)}`.trim());
        input = sourceTmp;
      }
      if (sourceTmp) options = this.sourceOptions(referer, false);
      check();
    } catch (e) {
      dropSource();
      this.stop(id);
      throw e;
    }
    const playlist = path.join(dir, 'index.m3u8');
    const work = this.encode({ input, options, work: dir, burn, height, fps, matrix, fast, targetH: quality, engine,
      out: ['-force_key_frames', `expr:gte(t,n_forced*${SEGMENT})`,
        '-f', 'hls', '-hls_time', String(SEGMENT), '-hls_list_size', '0', '-hls_playlist_type', 'vod',
        '-hls_flags', 'independent_segments+temp_file', '-hls_segment_filename', 'seg%05d.ts', 'index.m3u8'],
      onProc: (p) => { session.proc = p; if (session.stopped) p.kill(); },
      onProgress: (secs) => { if (duration) session.progress = Math.min(99, Math.round(secs / duration * 100)); } });
    const result = { id, url: this.url(id), duration, mode };
    const done = work.then(() => {
      const text = fs.existsSync(playlist) ? fs.readFileSync(playlist, 'utf8') : '';
      if (!text.includes('#EXT-X-ENDLIST')) throw new Error('Não consegui melhorar a imagem.');
      const total = [...text.matchAll(/#EXTINF:([\d.]+)/g)].reduce((a, m) => a + parseFloat(m[1]), 0);
      if (duration && total < duration * 0.9) throw new Error(`Não consegui melhorar a imagem. vídeo incompleto (${total.toFixed(0)}s de ${duration.toFixed(0)}s)`);
      dropSource();
      session.phase = 'ready';
      session.progress = 100;
      if (cacheKey) {
        try { fs.writeFileSync(path.join(dir, 'meta.json'), JSON.stringify({ duration, height: lines ?? height })); } catch {}
        this.evictCache();
      }
      return result;
    }).catch((e) => { dropSource(); this.stop(id); throw e; });
    done.catch(() => {});
    // Pronto para assistir antes do fim, com a folga do canStart; no pior caso, junto com o done.
    const started = new Promise((resolve, reject) => {
      const timer = setInterval(() => { if (canStart(duration, this.ready(session), (Date.now() - session.startedAt) / 1000)) { clearInterval(timer); resolve(result); } }, 500);
      done.then(resolve, reject).finally(() => clearInterval(timer));
    });
    started.catch(() => {});
    return { id, session, started, done };
  }
  stop(id = this.current) {
    const session = id && this.sessions.get(id);
    if (!session) return;
    this.sessions.delete(session.id);
    session.stopped = true;
    if (this.current === session.id) this.current = null;
    try { session.proc?.kill(); } catch {}
    // Cache persiste entre reproduções; só o diretório temporário (sem cache) é
    // apagado. No Windows o processo morto ainda segura o arquivo por um instante.
    if (!session.cached) {
      try { fs.rmSync(session.dir, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch {}
    }
  }
  // Guarda 5 de cada método: os do Anime4K não podem apagar os do Real-ESRGAN, que levam horas.
  evictCache() {
    const MAX = 5;
    let entries;
    try { entries = fs.readdirSync(this.cacheDir, { withFileTypes: true }).filter((e) => e.isDirectory()); } catch { return; }
    const inUse = new Set([...this.sessions.values()].map((s) => s.dir));
    const list = entries.map((e) => { const p = path.join(this.cacheDir, e.name); let mt = 0; try { mt = fs.statSync(p).mtimeMs; } catch {} return { p, mt }; })
      .filter((x) => !inUse.has(x.p)).sort((a, b) => b.mt - a.mt);
    const slow = (x) => x.p.endsWith('-r');
    for (const x of [...list.filter(slow).slice(MAX), ...list.filter((x) => !slow(x)).slice(MAX)]) { try { fs.rmSync(x.p, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 }); } catch {} }
  }
  // Fechar no meio deixa o episódio baixado e a melhoria pela metade; só o que tem meta.json terminou.
  cleanLeftovers(temp) {
    const remove = (p) => { try { fs.rmSync(p, { recursive: true, force: true }); } catch {} };
    const list = (dir) => { try { return fs.readdirSync(dir).map((name) => path.join(dir, name)); } catch { return []; } };
    const inUse = new Set([...this.sessions.values()].map((s) => s.dir));
    for (const p of list(temp)) if (/^senpaicast-(src|a4k|local)-/.test(path.basename(p))) remove(p);
    for (const p of list(this.cacheDir)) if (!inUse.has(p) && !fs.existsSync(path.join(p, 'meta.json'))) remove(p);
  }
  clearCache() {
    const inUse = new Set([...this.sessions.values()].map((s) => s.dir));
    let entries;
    try { entries = fs.readdirSync(this.cacheDir, { withFileTypes: true }).filter((e) => e.isDirectory()); } catch { return 0; }
    let freed = 0;
    for (const e of entries) {
      const p = path.join(this.cacheDir, e.name);
      if (inUse.has(p)) continue;
      try { fs.rmSync(p, { recursive: true, force: true, maxRetries: 5, retryDelay: 100 }); freed++; } catch {}
    }
    return freed;
  }
  cacheInfo() {
    let count = 0, bytes = 0;
    let entries;
    try { entries = fs.readdirSync(this.cacheDir, { withFileTypes: true }).filter((e) => e.isDirectory()); } catch { return { count: 0, bytes: 0 }; }
    for (const e of entries) {
      const p = path.join(this.cacheDir, e.name);
      try {
        // A tela pergunta a cada segundo e são centenas de pedaços por episódio: soma uma vez só.
        const at = fs.statSync(path.join(p, 'meta.json')).mtimeMs;
        if (this.sizes.get(p)?.at !== at) this.sizes.set(p, { at, bytes: fs.readdirSync(p).reduce((n, f) => n + fs.statSync(path.join(p, f)).size, 0) });
        bytes += this.sizes.get(p).bytes;
        count++;
      } catch {} // sem meta.json não terminou
    }
    return { count, bytes };
  }
  file(id, name) {
    const session = this.sessions.get(id);
    if (!session || !/^(index\.m3u8|seg\d{5}\.ts)$/.test(name)) return null;
    const file = path.join(session.dir, name);
    return fs.existsSync(file) ? file : null;
  }
  // Segundos já melhorados. O ffmpeg só dá o nome final ao pedaço quando ele está completo.
  ready(session) {
    if (session.phase === 'ready') return session.duration;
    while (fs.existsSync(path.join(session.dir, `seg${String(session.made).padStart(5, '0')}.ts`))) session.made++;
    return session.made * SEGMENT;
  }
  // O que a TV e o player pedem. Pedaço que ainda não existe segura a resposta até ficar pronto.
  async serve(id, name) {
    const session = this.sessions.get(id);
    if (!session) return null;
    if (name === 'ready') return JSON.stringify({ seconds: this.ready(session), done: session.phase === 'ready' });
    if (name === 'index.m3u8' && session.phase === 'transcoding' && session.duration) session.live = true;
    if (name === 'index.m3u8' && session.live) return livePlaylist(session.duration);
    const i = parseInt(name.slice(3), 10), last = session.live && i === segmentCount(session.duration) - 1;
    while (session.live && session.phase === 'transcoding' && (last || this.ready(session) <= i * SEGMENT)) {
      if (session.stopped) return null;
      await new Promise((r) => setTimeout(r, 200));
    }
    const parts = [];
    for (let k = i, f = this.file(id, name); f; f = last ? this.file(id, `seg${String(++k).padStart(5, '0')}.ts`) : null) parts.push(fs.readFileSync(f));
    return parts.length ? Buffer.concat(parts) : null;
  }
}

// ---------- Melhoria de arquivos locais (salva no PC, sem TV) ----------
// Navega nas pastas do PC e transcodifica um vídeo já baixado com Anime4K, salvando
// um MP4 novo em <pasta do vídeo>\melhorados. Reusa probe/chainFor/extractSubtitles
// do Enhancer. Um job por vez (GPU); os demais esperam na fila.
const LOCAL_VIDEO_EXT = /\.(mp4|m4v|mkv|webm|mov|avi|ts|m2ts|flv|wmv)$/i;

function localVideo(filePath) {
  if (typeof filePath !== 'string' || !LOCAL_VIDEO_EXT.test(filePath)) throw new Error('Escolha um arquivo de vídeo.');
  const resolved = path.resolve(filePath);
  if (!fs.existsSync(resolved) || !fs.statSync(resolved).isFile()) throw new Error('Arquivo não encontrado.');
  return resolved;
}
// O vídeo do PC que veio no lugar de um link; null se não for um caminho do Windows.
const videoFromPath = (value) => /^([a-z]:[\\/]|\\\\)/i.test(value ?? '') ? localVideo(value) : null;
const VIDEO_TYPES = { '.mp4': 'video/mp4', '.m4v': 'video/mp4', '.mkv': 'video/x-matroska', '.webm': 'video/webm', '.mov': 'video/quicktime', '.avi': 'video/x-msvideo', '.ts': 'video/mp2t', '.m2ts': 'video/mp2t', '.flv': 'video/x-flv', '.wmv': 'video/x-ms-wmv' };

// Entrega o arquivo inteiro ou o pedaço pedido (Range), sem carregar tudo na memória.
function sendFile(req, res, file) {
  const { size } = fs.statSync(file), m = /^bytes=(\d*)-(\d*)$/.exec(req.headers.range ?? ''), part = m && (m[1] || m[2]);
  const start = !part ? 0 : m[1] ? +m[1] : Math.max(0, size - m[2]), end = part && m[1] && m[2] ? Math.min(+m[2], size - 1) : size - 1;
  const headers = { 'Content-Type': VIDEO_TYPES[path.extname(file).toLowerCase()], 'Accept-Ranges': 'bytes', 'Cache-Control': 'no-store' };
  if (part && start > end) { res.writeHead(416, { 'Content-Range': `bytes */${size}` }); return res.end(); }
  if (part) headers['Content-Range'] = `bytes ${start}-${end}/${size}`;
  res.writeHead(part ? 206 : 200, { ...headers, 'Content-Length': end - start + 1 });
  if (req.method === 'HEAD' || !size) return res.end();
  const stream = fs.createReadStream(file, { start, end });
  stream.on('error', () => res.destroy());
  res.on('close', () => stream.destroy());
  stream.pipe(res);
}

export class LocalEnhancer {
  constructor({ enhancer, outputDirName = 'melhorados' } = {}) {
    this.enhancer = enhancer;
    this.ffmpeg = enhancer?.ffmpeg ?? 'ffmpeg';
    this.outputDirName = outputDirName;
    this.jobs = [];
    this.running = null;
  }
  // Atalhos pras pastas onde os episódios costumam estar (resolve as conhecidas
  // do Windows, incluindo Desktop redirecionado pro OneDrive).
  shortcuts() {
    const home = os.homedir();
    const defs = [
      { name: 'Downloads', icon: '📥', paths: [path.join(home, 'Downloads')] },
      { name: 'Vídeos', icon: '🎬', paths: [path.join(home, 'Videos')] },
      { name: 'Documentos', icon: '📄', paths: [path.join(home, 'Documents')] },
      { name: 'Área de Trabalho', icon: '🖥️', paths: [path.join(home, 'Desktop'), path.join(home, 'OneDrive', 'Desktop'), path.join(home, 'OneDrive', 'Área de Trabalho')] },
    ];
    return defs.map((d) => ({ name: d.name, icon: d.icon, path: d.paths.find((p) => fs.existsSync(p)) })).filter((s) => s.path);
  }
  // Sem caminho, lista as unidades (C:\, D:\…). Com caminho, lista subpastas e
  // arquivos de vídeo. Só nomes são expostos; o conteúdo só sai para o Castor, neste PC.
  // Pastas de sistema/ocultas ficam de fora pra navegação ficar limpa.
  list(dir) {
    const shortcuts = this.shortcuts();
    if (!dir) {
      const drives = [];
      for (let c = 67; c <= 90; c++) { const d = `${String.fromCharCode(c)}:\\`; if (fs.existsSync(d)) drives.push(d); }
      return { path: null, name: null, parent: null, drives, shortcuts, dirs: [], files: [] };
    }
    const resolved = path.resolve(dir);
    if (!fs.existsSync(resolved) || !fs.statSync(resolved).isDirectory()) throw new Error('Pasta não encontrada.');
    const entries = fs.readdirSync(resolved, { withFileTypes: true });
    const sys = new Set(['system volume information', 'recovery', 'config.msi', 'msocache', 'perflogs', '$windows.~bt', '$windows.~ws', 'documents and settings']);
    const hidden = (n) => n.startsWith('$') || n.startsWith('.') || sys.has(n.toLowerCase());
    const dirs = entries.filter((e) => e.isDirectory() && !hidden(e.name)).map((e) => ({ name: e.name, path: path.join(resolved, e.name) })).sort((a, b) => a.name.localeCompare(b.name, 'pt-BR'));
    const files = entries.filter((e) => e.isFile() && LOCAL_VIDEO_EXT.test(e.name))
      .map((e) => ({ name: e.name, path: path.join(resolved, e.name), size: fs.statSync(path.join(resolved, e.name)).size }))
      .sort((a, b) => a.name.localeCompare(b.name, 'pt-BR'));
    const up = path.dirname(resolved);
    return { path: resolved, name: path.basename(resolved) || resolved, parent: up === resolved ? null : up, drives: [], shortcuts, dirs, files };
  }
  add(filePath, fast, quality, engine) {
    if (!this.enhancer) throw new Error('A melhoria de imagem não está disponível.');
    const resolved = localVideo(filePath);
    const targetH = [1080, 1440, 2160].includes(+quality) ? +quality : 1080;
    const dir = path.dirname(resolved), stem = (n) => path.basename(n, path.extname(n)).toLowerCase();
    // ep.mkv e ep.mp4 na mesma pasta: o nome completo evita que uma cópia apague a outra.
    const twin = fs.readdirSync(dir).some((n) => LOCAL_VIDEO_EXT.test(n) && stem(n) === stem(resolved) && n.toLowerCase() !== path.basename(resolved).toLowerCase());
    const outPath = path.join(dir, this.outputDirName, `${twin ? path.basename(resolved) : path.basename(resolved, path.extname(resolved))}.mp4`);
    const job = { id: randomBytes(6).toString('hex'), name: path.basename(resolved), path: resolved, outPath, fast: !!fast, targetH, engine, phase: 'queued', progress: 0, mode: null, error: null, proc: null };
    this.jobs.push(job);
    this.pump();
    return job.id;
  }
  cancel(id) {
    const job = this.jobs.find((j) => j.id === id);
    if (!job) return false;
    if (job.phase === 'queued') { this.jobs = this.jobs.filter((j) => j !== job); return true; }
    if (job.phase === 'transcoding') { job.phase = 'cancelled'; try { job.proc?.kill(); } catch {} }
    return true;
  }
  clearDone() { this.jobs = this.jobs.filter((j) => j.phase === 'queued' || j.phase === 'transcoding'); }
  pump() {
    if (this.running || !this.enhancer) return;
    const job = this.jobs.find((j) => j.phase === 'queued');
    if (!job) return;
    this.running = job;
    this.run(job).catch(() => {}).finally(() => { this.running = null; this.trim(); this.pump(); });
  }
  trim() {
    const done = this.jobs.filter((j) => j.phase !== 'queued' && j.phase !== 'transcoding');
    if (done.length <= 10) return;
    const drop = new Set(done.slice(0, done.length - 10));
    this.jobs = this.jobs.filter((j) => !drop.has(j));
  }
  async run(job) {
    const enh = this.enhancer;
    // Grava ao lado e só troca no fim: falhar ou cancelar não toca na cópia que já existia.
    const partial = job.outPath.replace(/\.mp4$/, '.parcial.mp4');
    const check = () => { if (job.phase === 'cancelled') throw new Error('Cancelado.'); };
    let work = null;
    try {
      job.phase = 'transcoding';
      job.startedAt = Date.now();
      const { duration, height, lines, subtitle, fps, matrix } = await enh.probe(job.path, null, false);
      job.mode = enh.label(lines ?? height, job.fast, job.targetH, job.engine);
      work = fs.mkdtempSync(path.join(os.tmpdir(), 'senpaicast-local-'));
      let burn = '';
      if (subtitle != null && await enh.extractSubtitles(job.path, null, false, work, subtitle)) burn = ',subtitles=subs.ass:fontsdir=.';
      check();
      fs.mkdirSync(path.dirname(job.outPath), { recursive: true });
      await enh.encode({ input: job.path, work, burn, height, fps, matrix, fast: job.fast, targetH: job.targetH, engine: job.engine,
        out: ['-movflags', '+faststart', '-f', 'mp4', '-y', partial],
        onProc: (p) => { job.proc = p; if (job.phase === 'cancelled') p.kill(); },
        onProgress: (secs) => { if (duration) job.progress = Math.min(99, Math.round(secs / duration * 100)); } });
      check();
      fs.renameSync(partial, job.outPath);
      job.phase = 'ready';
      job.progress = 100;
    } catch (e) {
      if (job.phase !== 'cancelled') { job.phase = 'failed'; job.error = e.message; }
      try { fs.rmSync(partial, { force: true, maxRetries: 10, retryDelay: 100 }); } catch {}
    } finally {
      job.proc = null;
      if (work) { try { fs.rmSync(work, { recursive: true, force: true, maxRetries: 10, retryDelay: 100 }); } catch {} }
    }
  }
  status() {
    return this.jobs.map((j) => ({ id: j.id, name: j.name, path: j.path, outPath: j.outPath, fast: j.fast, phase: j.phase, progress: j.progress, eta: j.phase === 'transcoding' ? eta(j) : null, mode: j.mode, error: j.error }));
  }
}

// Link de episódio → página do anime (a que lista os episódios), quando dá
// para descobrir: TopAnimes e WordPress pelo próprio endereço, AnimesDigital
// pelo link no HTML. Assim o histórico/lastLink guarda a série, não o episódio.
export async function animeLinkFor(link, sites = null) {
  try {
    const u = new URL(link);
    const origin = u.origin;
    const path = u.pathname;
    if (topanimesKind(link) === 'episode') {
      const m = /^\/episodio\/(.+)-episodio-\d+\/?$/i.exec(path);
      if (m) return `${origin}/animes/${m[1]}/`;
      return await animeLinkFromPage(link, /^\/animes\/[A-Za-z0-9_-]+\/?$/);
    }
    const wp = wpSite(link, sites);
    if (wp?.type === 'episode') {
      const m = /^\/episodio\/(.+?)-(?:episodio|episode)-\d+\/?$/i.exec(path);
      if (m) return `${origin}/anime/${m[1]}/`;
      return await animeLinkFromPage(link, /^\/anime\/[a-z0-9-]+\/?$/i);
    }
    if (animesdigitalKind(link) === 'episode')
      return await animeLinkFromPage(link, /^\/anime\/a\/[A-Za-z0-9]+\/?$/i);
    return null;
  } catch { return null; }
}

async function animeLinkFromPage(url, pathRe) {
  try {
    const html = await fetchHtml(url, { name: 'O site', timeoutMs: 15_000 });
    const base = new URL(url);
    for (const m of html.matchAll(/href=["']([^"']+)["']/gi)) {
      let abs;
      try { abs = new URL(m[1].replace(/&amp;/g, '&'), base); } catch { continue; }
      if (normalHost(abs.hostname) === normalHost(base.hostname) && pathRe.test(abs.pathname)) return abs.href;
    }
  } catch {}
  return null;
}

// Link de episódio vira link do anime + o episódio em si: o histórico guarda a
// série (para o campo continuar servindo de lista) e o episódio não se perde.
export async function canonicalizeLink(link, episode, sites = null) {
  if (episode !== undefined) return { link, episode };
  const anime = await animeLinkFor(link, sites);
  return anime ? { link: anime, episode: link } : { link, episode };
}

// ---------- Fila de episódios ----------
// Resolve um link (com episódio opcional) na URL de stream + metadados. Sem
// episódio numa página de anime, devolve a lista pra escolher.
export async function resolveLink(link, episode, audio, sites = null, progress = null) {
  const step = (text) => progress?.(text);
  const animeId = animefireAnimeId(link);
  const wp = wpSite(link, sites);
  const ifp = ifProject(link);
  if (animeId) {
    if (episode === undefined) { step('Buscando os episódios no AnimeFire…'); return { choose: await animefireEpisodes(animeId) }; }
    if (typeof episode !== 'string' || !/^[A-Za-z0-9_-]{1,64}$/.test(episode)) throw new HttpError(400, 'Episódio inválido.');
    step('Buscando o vídeo no AnimeFire…');
    return { streamUrl: await animefireStream(episode, audio), referer: 'https://animefire.one/', format: 'hls' };
  } else if (wp?.type === 'anime') {
    step(`Buscando os episódios no ${wp.site.name}…`);
    if (episode === undefined) return { choose: await wpEpisodes(wp.site, link) };
    const epUrl = wpEpisodeUrl(episode, sites);
    if (!epUrl) throw new HttpError(400, 'Episódio inválido.');
    step(`Buscando o vídeo no ${wp.site.name}…`);
    return { streamUrl: await wpStream(wp.site, epUrl), delivery: 'DELIVERY_SERVE', referer: epUrl };
  } else if (wp?.type === 'episode') {
    step(`Buscando o vídeo no ${wp.site.name}…`);
    return { streamUrl: await wpStream(wp.site, link), delivery: 'DELIVERY_SERVE', referer: link };
  } else if (ifp) {
    step('Buscando no Infinite Fansub…');
    if (episode === undefined) return { choose: await ifEpisodes(link) };
    const odUrl = ifEpisodeUrl(episode);
    if (!odUrl) throw new HttpError(400, 'Episódio inválido.');
    return { streamUrl: odUrl, referer: 'https://infinitefansub.com/' };
  }
  const tap = topanimesKind(link);
  if (tap === 'anime') {
    step('Buscando os episódios no TopAnimes…');
    if (episode === undefined) return { choose: await topanimesEpisodes(link) };
    const tapEp = parseLink(episode);
    if (!tapEp || topanimesKind(tapEp) !== 'episode') throw new HttpError(400, 'Episódio inválido.');
    return await topanimesStream(tapEp, progress);
  }
  if (tap === 'episode') return await topanimesStream(link, progress);
  const ad = animesdigitalKind(link);
  if (ad === 'anime') {
    step('Buscando os episódios no AnimesDigital…');
    if (episode === undefined) return { choose: await animesdigitalEpisodes(link) };
    const adEp = parseLink(episode);
    if (!adEp || animesdigitalKind(adEp) !== 'episode') throw new HttpError(400, 'Episódio inválido.');
    step('Buscando o vídeo no AnimesDigital…');
    return { streamUrl: await animesdigitalStream(adEp), delivery: 'DELIVERY_SERVE', referer: adEp };
  }
  if (ad === 'episode') {
    step('Buscando o vídeo no AnimesDigital…');
    return { streamUrl: await animesdigitalStream(link), delivery: 'DELIVERY_SERVE', referer: link };
  }
  const learned = sites?.forHost(new URL(link).hostname);
  if (learned?.kind === 'players') {
    const epLink = episode !== undefined ? parseLink(episode) : null;
    if (episode !== undefined && (!epLink || normalHost(new URL(epLink).hostname) !== learned.host)) throw new HttpError(400, 'Episódio inválido.');
    if (!epLink && !isEpisodeLikeUrl(link)) { step('Buscando os episódios…'); return { choose: await embedEpisodes(link) }; }
    const page = epLink ?? link;
    const found = await embedStream(page, true, progress);
    if (!found) throw new Error('Não achei um vídeo tocável neste episódio.');
    // CDN que exige o Referer da página do player ou googlevideo preso ao IP:
    // o Castor serve a TV com os headers, e as legendas vão junto.
    const serve = found.needsReferer || /googlevideo\.com\//i.test(found.url);
    return {
      streamUrl: found.url, referer: found.referer,
      format: /\.m3u8(\?|$)/i.test(found.url) ? 'hls' : undefined,
      delivery: serve ? 'DELIVERY_SERVE' : undefined,
      headers: { Referer: found.referer, 'User-Agent': BROWSER_UA, 'Sec-Fetch-Dest': 'video', 'Sec-Fetch-Mode': 'no-cors' },
      captions: found.captions ?? undefined, subtitle: found.subtitle ?? undefined,
      cacheTag: 'pl2',
    };
  }
  if (learned?.kind === 'direct') {
    if (episode === undefined) return { choose: await directEpisodes(learned.name, link) };
    const dUrl = parseLink(episode);
    if (!dUrl || !isDirectVideo(dUrl)) throw new HttpError(400, 'Episódio inválido.');
    return { streamUrl: dUrl, referer: link };
  }
  const host = new URL(link).hostname;
  if (/^(www\.)?animefire\.one$/.test(host)) throw new HttpError(400, 'No AnimeFire, cole o link de um anime (a página com a lista de episódios).');
  if (WP_SITES.some((s) => s.host.test(host))) throw new HttpError(400, 'Cole o link de um anime ou de um episódio desse site.');
  if (/^(www\.)?infinitefansub\.com$/.test(host)) throw new HttpError(400, 'No Infinite Fansub, cole o link de um projeto (a página com os episódios).');
  if (/^(www\.)?topanimes\.org$/.test(host)) throw new HttpError(400, 'No TopAnimes, cole o link de um anime (a página com a lista de episódios) ou de um episódio.');
  if (/^(www\.)?animesdigital\.org$/.test(host)) throw new HttpError(400, 'No AnimesDigital, cole o link de um anime (a página com a lista de episódios) ou de um episódio.');
  const streamUrl = sourceFor(link).stream?.url ?? null;
  if (!streamUrl && sites) {
    // Site desconhecido: os agentes avaliam na hora. Aprovando o acesso aos
    // episódios, o site entra na lista e o link resolve como os nativos.
    step('Avaliando o site novo com os agentes…');
    try {
      const probe = await probeSite(link, sites);
      const site = probe.ok && sites.forHost(host);
      // No WordPress, só /anime/ e /episodio/ têm resolvedor; outra página voltaria aqui para sempre.
      if (site && (site.kind !== 'wp' || wpSite(link, sites))) return resolveLink(link, episode, audio, sites, progress);
    } catch {}
  }
  return { streamUrl };
}

// Chave estável do cache: o stream resolvido pode ter token que expira, então
// indexamos pelo link + episódio + modo rápido (não pela URL do stream).
export function cacheKeyFor(link, episode, fast, audio, quality = 1080, engine, cacheTag) {
  // Dublado é o padrão (mantém a chave legada); legendado ganha sufixo próprio pra
  // não reaproveitar o transcode de uma faixa na outra (áudio/hardsub diferentes).
  const leg = audio === 'legendado' ? '|legendado' : '';
  const q = quality === 1080 ? '' : `|${quality}`; // 1080p é o padrão e também mantém a chave antiga
  const tag = cacheTag ? `|${cacheTag}` : ''; // ex.: tap2 — fonte 1080p + legenda queimada
  return createHash('sha256').update(`${link}|${episode ?? ''}|${fast ? 1 : 0}${leg}${q}${tag}`).digest('hex').slice(0, 32) + (engine === 'esrgan' ? '-r' : '');
}

// Enquanto um episódio toca, o próximo já transcodifica em background; quando o
// atual termina, o próximo entra sozinho. Um preparo por vez (GPU).
export class Queue {
  constructor({ castor, enhancer }) {
    this.castor = castor;
    this.enhancer = enhancer;
    this.items = [];
    this.preparing = null; // o próximo da fila, em segundo plano
    this.job = null; // o que vai para a TV assim que ficar pronto
    this.finishing = new Set(); // já passando, com o resto ainda sendo melhorado
    this.watching = null; // sessão aberta no player do PC
    this.advancing = false;
    this.autoPlay = true;
    this.pending = null;
    this.error = null;
    this.onCast = null;
    castor.onEnded = (early) => this.advance(false, early);
  }
  async cast(info, session) {
    const oldId = this.castor.cast?.enhanceId;
    await this.castor.start(info.link, session.url, { delivery: 'DELIVERY_SERVE', enhanceId: session.id, enhanceMode: session.mode, duration: session.duration });
    if (oldId && oldId !== session.id) this.enhancer.stop(oldId);
    this.pending = null;
    info.mode = session.mode;
    this.onCast?.(info);
  }
  // Começa um preparo do qual dá para desistir em qualquer etapa (baixando, lendo ou gravando).
  prepare(item, queued = false, progress = null) {
    const job = { item, queued, cancelled: false, id: null, session: null, error: null };
    job.started = new Promise((resolve) => { job.start = resolve; });
    job.done = new Promise((resolve, reject) => {
      job.cancel = () => {
        job.cancelled = true;
        if (job.id) this.enhancer.stop(job.id);
        reject(new Error('Cancelado.'));
      };
      const opts = { referer: item.referer, format: item.format, queued, fast: item.fast, quality: item.quality, engine: item.engine, cacheKey: item.cacheKey, subtitle: item.subtitle, cancelled: () => job.cancelled };
      if (progress) opts.progress = progress;
      this.enhancer.prepare(item.streamUrl, opts)
        .then(({ id, started, done }) => {
          job.id = id;
          started?.then(job.start, () => {});
          if (job.cancelled) this.enhancer.stop(id);
          this.showProgress(job);
          return done;
        })
        .then((session) => { job.session = session; resolve(session); }, (e) => { job.error = e.message; reject(e); });
    });
    job.done.catch(() => {});
    return job;
  }
  // Espera o episódio inteiro ou, se pediram, só a folga para começar. O resto termina em segundo plano.
  async waitFor(job, watching = false) {
    const session = await (job.item.live ? Promise.race([job.started, job.done]) : job.done);
    if (job.session || job === this.preparing) return session;
    job.watching = watching;
    this.finishing.add(job);
    job.done.catch((e) => {
      if (job.cancelled) return;
      if (this.pending?.session.id === session.id) this.pending = null;
      const c = this.castor.cast;
      if (!watching && (c?.enhanceId !== session.id || c.phase === 'ended')) return; // pararam ou trocaram de episódio
      this.error = `A melhoria parou no meio. ${e.message}`;
      if (!watching) c.phase = 'failed';
    }).finally(() => { this.finishing.delete(job); this.kick(); });
    return session;
  }
  // O preparo do próximo vira a barra de progresso principal quando chega a vez dele.
  showProgress(job) {
    const s = this.enhancer.sessions.get(job.id);
    if (s) s.queued = job.queued;
  }
  async play(job, hold = false) {
    this.job = job;
    job.queued = false;
    this.showProgress(job);
    try {
      const session = await this.waitFor(job);
      job.session ??= session;
      if (this.autoPlay && !hold) await this.cast(job.item, session);
      else this.pending = { info: job.item, session };
      // Desistiu enquanto a TV abria o vídeo.
      if (job.cancelled && this.castor.cast?.enhanceId === session.id) await this.castor.control('stop');
    } finally { if (this.job === job) this.job = null; }
  }
  async playNow(info, progress = null) {
    this.cancelAll();
    const job = this.prepare(info, false, progress);
    try { await this.play(job); }
    catch (e) { if (!job.cancelled) throw e; }
    finally { this.kick(); }
  }
  // Melhora e devolve o que o player do app abre, sem mexer na TV nem na fila.
  async watch(info, progress = null) {
    if (this.job) {
      if (this.job === this.preparing) this.preparing = null;
      this.job.cancel();
    }
    this.stopWatching();
    // Se o próximo da fila é o mesmo episódio, aproveita o preparo dele.
    const next = this.preparing;
    const job = next && !next.error && next.item.cacheKey === info.cacheKey ? next : this.prepare(info, false, progress);
    this.job = job;
    this.error = null;
    job.queued = false;
    this.showProgress(job);
    try {
      const { id, url, mode } = await this.waitFor(job, true);
      info.mode = mode;
      const session = this.enhancer.sessions.get(id);
      this.onCast?.(info);
      // shortcut: a sessão fica aberta até o próximo Assistir no PC; se pesar, o player avisa ao fechar.
      if (session.phase === 'transcoding') { if (job !== this.preparing) this.watching = id; return url; }
      if (job !== this.preparing) this.enhancer.stop(id); // o arquivo fica no cache
      return path.join(session.dir, 'index.m3u8');
    } catch (e) {
      if (!job.cancelled) throw e;
      return null;
    } finally {
      if (this.job === job) this.job = null;
      this.kick();
    }
  }
  // Desiste do que ainda está sendo melhorado para o player do PC. Devolve se havia algo.
  stopWatching() {
    const jobs = [...this.finishing].filter((j) => j.watching);
    for (const j of jobs) j.cancel();
    if (this.watching) this.enhancer.stop(this.watching);
    this.watching = null;
    return jobs.length > 0;
  }
  async startPending() {
    if (!this.pending) return false;
    const { info, session } = this.pending;
    await this.cast(info, session);
    this.error = null;
    this.pump();
    return true;
  }
  add(info) {
    this.items.push(info);
    this.error = null;
    this.kick();
  }
  kick() {
    this.pump();
    const c = this.castor.cast;
    if (!c || c.phase === 'ended' || c.phase === 'failed') this.advance();
  }
  pump() {
    if (this.preparing || this.job || this.finishing.size || !this.items.length || !this.enhancer) return;
    this.preparing = this.prepare(this.items[0], true);
  }
  // Pula o episódio atual e entra o próximo da fila na hora. Se o próximo ainda
  // estiver preparando, a TV para e o preparo vira a barra de progresso principal.
  async skip() {
    if (!this.items.length) throw new Error('Não há próximo episódio na fila.');
    const c = this.castor.cast;
    if (c && c.phase !== 'ended' && c.phase !== 'failed') {
      try { await this.castor.control('stop'); } catch {}
    }
    await this.advance(true);
  }
  // Episódio que não dá para preparar é pulado, com aviso. Se quem falhou foi a TV,
  // ele fica pronto esperando o Iniciar, em vez de a fila inteira se perder. Com hold também espera.
  async advance(propagateError = false, hold = false) {
    if (this.advancing || this.job || this.pending || !this.items.length || !this.enhancer || [...this.finishing].some((j) => j.watching)) return;
    this.advancing = true;
    let failure = null;
    try {
      while (this.items.length && !this.job) {
        const item = this.items.shift();
        const early = this.preparing?.item === item ? this.preparing : null;
        this.preparing = null;
        let job = early ?? this.prepare(item);
        try {
          try { await this.play(job, hold); }
          catch (e) {
            if (!early || job.cancelled || job.session) throw e;
            await this.play(job = this.prepare(item), hold); // o preparo antecipado falhou: tenta mais uma vez
          }
          failure = null;
          break;
        } catch (e) {
          if (job.cancelled) continue;
          failure = e;
          this.error = `Não deu para passar “${item.title ?? 'o episódio'}”. ${e.message}`;
          if (job.session) { this.pending = { info: item, session: job.session }; break; }
        }
      }
    } finally { this.advancing = false; }
    this.pump();
    if (failure && propagateError) throw failure;
  }
  remove(i) {
    const [item] = this.items.splice(i, 1);
    if (item && this.preparing?.item === item) {
      this.preparing.cancel();
      this.preparing = null;
      this.pump();
    }
  }
  clear() {
    this.items = [];
    this.preparing?.cancel();
    this.preparing = null;
    if (this.pending) this.enhancer.stop(this.pending.session.id);
    this.pending = null;
    this.error = null;
  }
  // Além da fila, desiste do que ia para a TV. Devolve se havia algo a desistir.
  cancelAll() {
    const job = this.job;
    this.job = null;
    this.clear();
    job?.cancel();
    return this.stopWatching() || !!job;
  }
  status() {
    return this.items.map((it) => {
      const prep = this.preparing?.item === it ? this.preparing : null;
      const sess = prep?.id ? this.enhancer.sessions.get(prep.id) : null;
      return { title: it.title ?? null, number: it.number ?? null,
        preparing: !!prep && !prep.session, ready: !!prep?.session,
        progress: prep?.session ? 100 : (sess?.progress ?? 0), mode: (prep?.session ?? sess)?.mode ?? null, error: prep?.error ?? null };
    });
  }
}

// O que a tela pediu, já conferido. O Castor reduz tudo para 1080p na TV; melhorar além disso só gastaria tempo.
export function queueItem(link, body, { streamUrl, referer, format, subtitle, cacheTag }, tv, episode = body.episode) {
  const engine = body.engine === 'esrgan' ? 'esrgan' : 'anime4k', fast = !!body.fast && engine === 'anime4k';
  const asked = [720, 1080, 1440, 2160].includes(+body.quality) ? +body.quality : 1080, quality = tv ? Math.min(asked, 1080) : asked;
  return { link, episode, streamUrl, referer, format, subtitle: subtitle ?? null, title: body.title ?? null, number: body.number ?? null, fast, quality, engine,
    live: !!body.live && engine === 'anime4k', // o Real-ESRGAN é lento demais para passar enquanto melhora
    audio: body.audio ?? null, cacheKey: cacheKeyFor(link, episode, fast, body.audio, quality, engine, cacheTag) };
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

export function createApp({ castor, auth, page, enhancer, history = new History(), sites = new SiteStore(SITES_FILE) }) {
  const queue = enhancer ? new Queue({ castor, enhancer }) : null;
  const local = enhancer ? new LocalEnhancer({ enhancer }) : null;
  if (queue) queue.onCast = (info) => history.record({ link: info.link, episode: info.episode, title: info.title, number: info.number, enhance: info.engine !== 'none', fast: info.fast, audio: info.audio, mode: info.mode });
  // O que tocar: link de site ou caminho de um vídeo do PC, que já é o próprio vídeo.
  const readLink = async (body) => {
    const file = videoFromPath(body.url);
    if (file) return { link: file, file: { streamUrl: file, cacheTag: String(fs.statSync(file).mtimeMs) } }; // trocou o arquivo: melhora de novo
    const input = parseLink(body.url);
    if (!input) throw new HttpError(400, 'Cole um link completo, começando com http:// ou https://');
    const found = await canonicalizeLink(input, body.episode, sites);
    history.link(found.link);
    return found;
  };
  let casting = null; // o arquivo do PC que a TV está passando sem melhoria
  // O arquivo original vai para a TV. Com legenda dentro, ela é gravada na imagem: nem toda TV mostra a que vem à parte.
  const castFile = async (file, body, resolved, port, progress) => {
    progress('Analisando o vídeo…');
    const info = await enhancer?.probe(file, null, false).catch(() => null); // sem conseguir ler, deixa o Castor tentar
    if (info?.subtitle != null) {
      const item = queueItem(file, body, { ...resolved, cacheTag: `${resolved.cacheTag}|legenda` }, true, null);
      return queue.playNow({ ...item, engine: 'none', quality: 1080, live: true }, progress);
    }
    // O Castor só lê http: o arquivo é entregue por aqui.
    casting = { token: randomBytes(8).toString('hex'), file };
    progress('Enviando o vídeo para a TV…');
    await castor.start(file, `http://127.0.0.1:${port}/file/${casting.token}/video${path.extname(file).toLowerCase()}`, { delivery: 'DELIVERY_SERVE' });
    history.record({ link: file, title: body.title, enhance: false });
  };
  const handler = async (req, res) => {
    const url = (req.url ?? '/').split('?')[0];
    const send = (code, body, type = 'application/json; charset=utf-8') => {
      res.writeHead(code, { 'Content-Type': type, 'Cache-Control': 'no-store' });
      res.end(body);
    };
    if (req.method === 'GET' && (url === '/' || url === '/index.html')) {
      res.setHeader('Content-Security-Policy', "default-src 'self'; script-src 'self' 'unsafe-inline'; style-src 'unsafe-inline'; img-src data: https:; frame-ancestors 'none'");
      return send(200, page(), 'text/html; charset=utf-8');
    }
    if (req.method === 'GET' && url === '/browse') return send(200, browseHome(sites.publicList(), /[?&]lang=en\b/.test(req.url)), 'text/html; charset=utf-8');
    if (req.method === 'GET' && url === '/qrcode.js') {
      res.writeHead(200, { 'Content-Type': 'application/javascript; charset=utf-8', 'Cache-Control': 'no-store' });
      return res.end(fs.readFileSync(QRCODE));
    }
    if (url === '/favicon.ico') return send(204, '');
    // HLS local do Anime4K (já completo): o Castor (no mesmo PC) busca playlist e
    // segmentos. O nome é validado por regex, então não há path traversal.
    const hls = /^\/hls\/([a-f0-9]{16})\/(index\.m3u8|seg\d{5}\.ts|ready)$/.exec(url);
    if (req.method === 'GET' && hls) {
      const data = await enhancer?.serve(hls[1], hls[2]);
      if (!data) return send(404, '');
      const type = hls[2] === 'ready' ? 'application/json' : hls[2].endsWith('.m3u8') ? 'application/vnd.apple.mpegurl' : 'video/mp2t';
      res.writeHead(200, { 'Content-Type': type, 'Cache-Control': 'no-store' });
      return res.end(data);
    }
    // Só o Castor, neste PC, busca o arquivo; para a TV quem entrega é ele.
    const own = /^\/file\/([a-f0-9]{16})\/video\.\w+$/.exec(url);
    if (own && (req.method === 'GET' || req.method === 'HEAD')) {
      if (!isLocalSocket(req) || casting?.token !== own[1]) return send(404, '');
      return fs.existsSync(casting.file) ? sendFile(req, res, casting.file) : send(404, '');
    }
    try {
      if (url.startsWith('/api/')) {
        const host = hostOf(req);
        if (!localHostnames().has(host)) throw new HttpError(403, 'Endereço não autorizado.');
        const origin = req.headers.origin;
        if (origin && new URL(origin).hostname !== host) throw new HttpError(403, 'Origem não autorizada.');
      }
      // Playlist/legenda do Dailymotion servidas pelo próprio PC (o Castor e o
      // ffmpeg não conseguem buscar o master direto no cdndirector).
      const dmList = /^\/api\/dm\/playlist\/([A-Za-z0-9]+)$/.exec(url);
      if (req.method === 'GET' && dmList) {
        if (!isLocalSocket(req)) return send(403, '');
        const text = await dailymotionPlaylist(dmList[1]).catch(() => null);
        if (!text) return send(404, '');
        res.writeHead(200, { 'Content-Type': 'application/vnd.apple.mpegurl', 'Cache-Control': 'no-store' });
        return res.end(text);
      }
      const dmSub = /^\/api\/dm\/subtitle\/([a-f0-9]{16})$/.exec(url);
      if (req.method === 'GET' && dmSub) {
        if (!isLocalSocket(req)) return send(403, '');
        const text = await dailymotionSubtitle(dmSub[1]).catch(() => null);
        if (!text) return send(404, '');
        res.writeHead(200, { 'Content-Type': 'text/vtt; charset=utf-8', 'Cache-Control': 'no-store' });
        return res.end(text);
      }
      if (req.method === 'GET' && url === '/api/state') {
        if (!auth.configured) return send(200, JSON.stringify({ setup: isLocalSocket(req) ? 'here' : 'on-pc' }));
        if (!auth.valid(req)) return send(200, JSON.stringify({ login: true }));
        castor.tickEnhance?.();
        const main = enhancer && [...enhancer.sessions.values()].find((s) => s.phase === 'transcoding' && !s.queued && s.id !== castor.cast?.enhanceId);
        const onTv = enhancer?.sessions.get(castor.cast?.enhanceId);
        const finishing = onTv?.phase === 'transcoding' ? { progress: onTv.progress, ready: enhancer.ready(onTv) } : null; // a TV já passa, o resto ainda melhora
        const enhancing = main ? { progress: main.progress, mode: main.mode, eta: eta(main) } : queue?.job ? { progress: 0, mode: null } : null;
        const pending = queue?.pending ? { title: queue.pending.info.title ?? null, number: queue.pending.info.number ?? null } : null;
        return send(200, JSON.stringify({ tv: castor.device?.name ?? null, cast: castor.cast, enhancing, finishing, queue: queue ? queue.status() : [], queueError: queue?.error ?? null, activity: currentActivity(), hardware: enhancer?.hardware ?? null, autoPlay: queue ? queue.autoPlay : true, pending, cache: enhancer ? enhancer.cacheInfo() : { count: 0, bytes: 0 }, local: local ? local.status() : null, history: history.items, sites: sites.publicList(), lastLink: history.lastLink, phoneUrl: `http://${lanAddress()}:${PORT}` }));
      }
      if (req.method === 'GET' && url === '/api/local/list') {
        if (!auth.valid(req)) return send(200, JSON.stringify({ login: true }));
        const dir = new URL(req.url, 'http://localhost').searchParams.get('path');
        try { return send(200, JSON.stringify(local ? local.list(dir) : { error: 'A melhoria de imagem não está disponível.' })); }
        catch { return send(400, JSON.stringify({ error: 'Não consegui abrir essa pasta.' })); }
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
      if (url === '/api/queue') {
        if (!queue) throw new HttpError(400, 'A fila precisa da melhoria de imagem.');
        const { link, episode, file } = await readLink(body);
        const act = beginActivity();
        try {
          act.set('Analisando o link…');
          const resolved = file ?? await resolveLink(link, episode, body.audio, sites, act.set);
          if (resolved.choose) return send(200, JSON.stringify({ choose: resolved.choose, link }));
          if (!resolved.streamUrl) throw new HttpError(400, 'A fila precisa de um vídeo direto: AnimeFire, AnimesOnline, Infinite Fansub ou um link de arquivo.');
          act.set('Colocando na fila…');
          queue.add(queueItem(link, body, resolved, true, episode));
          return send(200, JSON.stringify({ ok: true, queued: true, link: file ? null : link }));
        } finally { act.done(); }
      }
      if (url === '/api/queue/clear') { queue?.clear(); return send(200, JSON.stringify({ ok: true })); }
      if (url === '/api/queue/remove') { queue?.remove(Number(body.index)); return send(200, JSON.stringify({ ok: true })); }
      if (url === '/api/queue/next') {
        if (!queue) throw new HttpError(400, 'A fila precisa da melhoria de imagem.');
        await queue.skip();
        return send(200, JSON.stringify({ ok: true }));
      }
      if (url === '/api/start') { const ok = await queue?.startPending(); return send(ok ? 200 : 400, JSON.stringify(ok ? { ok: true } : { error: 'Nada pronto pra iniciar.' })); }
      if (url === '/api/autoplay') { if (queue) queue.autoPlay = !!body.value; return send(200, JSON.stringify({ ok: true, autoPlay: queue ? queue.autoPlay : true })); }
      if (url === '/api/cache/clear') { const freed = enhancer?.clearCache() ?? 0; return send(200, JSON.stringify({ ok: true, freed })); }
      if (url === '/api/history/clear') { history.clear(); return send(200, JSON.stringify({ ok: true })); }
      if (url === '/api/sites/probe') {
        const link = parseLink(body.url);
        if (!link) throw new HttpError(400, 'Cole um link completo, começando com http:// ou https://');
        return send(200, JSON.stringify(await probeSite(link, sites)));
      }
      if (url === '/api/sites/check') {
        const s = sites.forHost(typeof body.host === 'string' ? body.host : '');
        if (!s) throw new HttpError(400, 'Esse site não está na lista.');
        return send(200, JSON.stringify(await probeSite(s.sample, sites)));
      }
      if (url === '/api/sites/remove') { sites.remove(typeof body.host === 'string' ? body.host : ''); return send(200, JSON.stringify({ ok: true })); }
      if (url === '/api/local/enhance') {
        if (!local) throw new HttpError(400, 'A melhoria de imagem não está disponível.');
        const id = local.add(body.path, body.fast, body.quality, body.engine === 'esrgan' ? 'esrgan' : 'anime4k');
        return send(200, JSON.stringify({ ok: true, id }));
      }
      if (url === '/api/local/cancel') { local?.cancel(body.id); return send(200, JSON.stringify({ ok: true })); }
      if (url === '/api/local/clear') { local?.clearDone(); return send(200, JSON.stringify({ ok: true })); }
      const action = /^\/api\/(cast|watch|pause|resume|stop|seek)$/.exec(url)?.[1];
      if (!action) throw new HttpError(404, 'Não encontrado.');
      let replyLink = null;
      if (action === 'cast' || action === 'watch') {
        const { link, episode, file } = await readLink(body);
        replyLink = file ? null : link; // o campo do link fica para os sites
        const act = beginActivity();
        try {
          act.set('Analisando o link…');
          const resolved = file ?? await resolveLink(link, episode, body.audio, sites, act.set);
          if (resolved.choose) return send(200, JSON.stringify({ choose: resolved.choose, link }));
          const { streamUrl, delivery, headers, captions } = resolved;
          if (body.enhance || action === 'watch') {
            if (!queue) throw new HttpError(400, 'A melhoria de imagem não está disponível.');
            if (!streamUrl) throw new HttpError(400, 'A melhoria de imagem precisa de um vídeo direto: AnimeFire, AnimesOnline, Infinite Fansub ou um link de arquivo.');
            const item = queueItem(link, body, resolved, action === 'cast', episode);
            if (action === 'watch') {
              act.set('Preparando o vídeo para assistir no PC…');
              return send(200, JSON.stringify({ ok: true, file: await queue.watch(item, act.set), mode: item.mode ?? null, link: replyLink }));
            }
            act.set('Preparando o vídeo para a TV…');
            await queue.playNow(item, act.set);
          } else if (file) {
            queue?.cancelAll();
            enhancer?.stop();
            await castFile(link, body, file, req.socket.localPort, act.set);
          } else {
            queue?.cancelAll();
            enhancer?.stop();
            act.set('Enviando o vídeo para a TV…');
            if (streamUrl) {
              const opts = { ...(delivery ? { delivery } : {}), ...(headers ? { headers } : {}), ...(captions?.length ? { captions } : {}) };
              if (Object.keys(opts).length) await castor.start(link, streamUrl, opts);
              else await castor.start(link, streamUrl);
            } else {
              await castor.start(link);
            }
            history.record({ link, episode, title: body.title, number: body.number, enhance: false, fast: false, audio: body.audio ?? null });
          }
        } finally { act.done(); }
      } else if (action === 'seek') {
        const c = castor.cast;
        let position = Number(body.position);
        if (body.by != null) {
          // Pulo relativo: o servidor soma a partir da posição efetiva (o alvo
          // do último seek, se a TV ainda não o alcançou), não o cliente.
          const by = Number(body.by);
          const base = c?.seekTarget != null && Date.now() - c.seekAt < 10_000 ? c.seekTarget : c?.position;
          if (!Number.isFinite(by) || base == null) throw new HttpError(400, 'O vídeo ainda não tem posição pra pular.');
          position = Math.max(0, base + by);
        }
        if (!Number.isFinite(position) || position < 0) throw new HttpError(400, 'Posição inválida.');
        if (c?.duration != null) position = Math.min(position, c.duration);
        const making = enhancer?.sessions.get(c?.enhanceId);
        if (making?.phase === 'transcoding') position = Math.min(position, Math.max(0, enhancer.ready(making) - 2 * SEGMENT)); // só até onde já foi melhorado
        await castor.control('seek', position);
      } else {
        const playing = castor.cast && castor.cast.phase !== 'ended' && castor.cast.phase !== 'failed';
        const gaveUp = action === 'stop' && queue?.cancelAll();
        if (!gaveUp || playing) await castor.control(action);
        if (action === 'stop') { queue?.clear(); enhancer?.stop(castor.cast?.enhanceId); }
      }
      send(200, JSON.stringify(replyLink ? { ok: true, link: replyLink } : { ok: true }));
    } catch (error) {
      const status = error.status ?? (error.name === 'TimeoutError' || /fetch failed/.test(error.message) ? 502 : 400);
      const message = status === 502 ? 'O Castor não respondeu. Ele está aberto?' : error.message;
      if (status >= 500) console.error(error);
      send(status, JSON.stringify({ error: message }));
    }
  };
  return http.createServer((req, res) => handler(req, res).catch((e) => { // sem isto, um arquivo que some no meio derruba o servidor
    console.error(e);
    if (!res.headersSent) res.writeHead(500);
    res.end();
  }));
}

// ---------- Inicialização ----------
if (process.argv[1] && path.resolve(process.argv[1]) === fileURLToPath(import.meta.url)) {
  const auth = new Auth(PASSWORD_FILE);
  const castor = new Castor();
  const enhancer = new Enhancer({ port: PORT });
  castor.enhancer = enhancer;
  const server = createApp({ castor, auth, enhancer, history: new History(HISTORY_FILE), page: () => fs.readFileSync(PAGE, 'utf8') });
  server.on('error', (error) => {
    console.error(error.code === 'EADDRINUSE' ? `A porta ${PORT} já está em uso. O Senpai Cast já deve estar aberto.` : error);
    process.exit(1);
  });
  server.listen(PORT, HOST, () => {
    enhancer.cleanLeftovers(os.tmpdir()); // com a porta aberta, não há outro Senpai Cast usando esses arquivos
    console.log(`Senpai Cast no ar: http://localhost:${PORT}`);
    console.log('No celular, use o endereço que o Castor mostra na rede (porta ' + PORT + ').');
  });
  const refresh = () => { refreshLan(castor.tvHost); castor.findTv().catch(() => {}); };
  refresh();
  setInterval(refresh, 15_000).unref();
  // O fim do episódio é percebido aqui, para a fila andar mesmo sem nenhuma tela aberta.
  setInterval(() => castor.tickEnhance(), 1000).unref();

  // Algo externo já apagou o server.mjs mais de uma vez. Se sumir de novo com o
  // servidor no ar, restaura do git na hora pra não quebrar a próxima inicialização.
  const self = fileURLToPath(import.meta.url);
  fs.watch(path.dirname(self), (event, file) => {
    if (file !== 'server.mjs' || fs.existsSync(self)) return;
    try {
      execSync('git restore -- server.mjs', { cwd: path.dirname(self) });
      console.log('[Senpai Cast] server.mjs tinha sumido; restaurado do git.');
    } catch (error) {
      console.error('[Senpai Cast] Não consegui restaurar o server.mjs:', error.message);
    }
  });
}
