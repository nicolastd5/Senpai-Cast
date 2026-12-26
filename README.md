<div align="center">

# 📺 MIDIATV

**Sua central de mídia na TV** — cole um link, melhore a imagem com Anime4K e assista na TV da sala. Controle tudo pelo celular, do sofá.

![MIDIATV](docs/screenshot.png)

</div>

---

## O que é

O MIDIATV pega um link de anime/vídeo (ou um arquivo já baixado no PC), resolve o stream, opcionalmente **melhora a imagem com [Anime4K](https://github.com/bloc97/Anime4K)** na GPU e envia pra TV via DLNA/Chromecast. Uma interface web responsiva funciona como **controle remoto no celular** e como **aplicativo de PC** (janela nativa + bandeja).

## Funcionalidades

- 📺 **Cast para a TV** (DLNA / Chromecast) a partir de um link ou arquivo direto.
- ✨ **Melhoria de imagem Anime4K** (opt-in): upscale + restore na GPU (NVIDIA NVENC + Vulkan/libplacebo), cadeia automática pela resolução da fonte, saída até 1080p, modo rápido.
- 🎞 **Melhorar episódios baixados no PC**: navegue nas pastas, escolha um vídeo e salve um MP4 melhorado em `melhorados/` — sem tocar na TV.
- 🗣 **Dublado ou legendado**: escolha a faixa quando o episódio oferece as duas.
- 📋 **Fila de episódios**: prepara o próximo em background enquanto um toca, avança sozinho, botão de pular, auto-play opcional.
- 🔥 **Hardsub**: queima a legenda soft de MKV de fansub no vídeo (aparece em qualquer TV).
- 🕘 **Histórico** com replay num toque + último link usado; 💾 **cache persistente** dos episódios melhorados (replay instantâneo).
- 📱 **Controle pelo celular** na mesma Wi-Fi (QR code gerado localmente, sem serviço externo).
- 🎬 **Player nativo** (LibVLC) pra assistir os arquivos no PC e **comparar original × melhorado** lado a lado, com playback sincronizado e A/B.
- 🖥 **App nativo Windows** (janela WebView2 + bandeja, sem console) **e** launcher `.cmd` resiliente (auto-restart + auto-restauração).

## Como funciona

```
celular/PC ──HTTP──> servidor (:8090) ──> Castor (:8091 API / :8410 media) ──> TV
                          │
                          └── ffmpeg + Anime4K (Vulkan/NVENC) ──> HLS / MP4 melhorado
```

- **`app/Server/`** — servidor HTTP **em C#** (ASP.NET Core), embutido no app nativo. É o **padrão: não precisa de Node**. Resolve os links, transcodifica com Anime4K, gerencia fila/cache/histórico e fala com o Castor.
- **`server.mjs`** — a mesma lógica em Node puro, mantida como **alternativa** (modo Node pelo menu da bandeja) e pro launcher `.cmd`.
- **`index.html`** — a interface (desktop + mobile), servida pelo servidor.
- **Castor** (`@castor-dev/cli`) — entrega o stream pra TV (DLNA/Chromecast).
- **`app/`** — aplicativo nativo Windows (.NET 10, WinForms + WebView2): janela + bandeja, Setup de dependências e o servidor embutido.

## Rodar

**App nativo (recomendado):** execute `dist/MIDIATV.exe` (ou o atalho na área de trabalho). Requer [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) e [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/). O servidor é **embutido em C# — não precisa de Node**. Na primeira execução, uma tela de **Setup baixa e instala automaticamente** o que faltar (ffmpeg com Vulkan/libplacebo e o Castor; Node só se você quiser o modo Node alternativo) — tudo portátil, dentro da pasta `tools/`, sem mexer no sistema.

**Launcher clássico:** `Iniciar MIDIATV.cmd` (sobe Castor + servidor em loop e abre o navegador).

Depois, abra `http://localhost:8090`, crie uma senha de 4 números e use o QR pra controlar pelo celular.

### Requisitos
- Windows, Node.js, ffmpeg/ffprobe com Vulkan + libplacebo (para o Anime4K), GPU NVIDIA (NVENC).
- `npm install` (traz o Castor).

## Compilar o app nativo

```cmd
dotnet publish app\MIDIATV.csproj -c Release -r win-x64 --self-contained false ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```

Detalhes em [`app/README.md`](app/README.md).

## Testes

```cmd
node --test server.test.mjs
```

## Stack

Node.js (HTTP puro) · ffmpeg + libplacebo/Vulkan + NVENC · Anime4K (GLSL) · Castor (Go) · .NET 10 / WinForms / WebView2 · HTML/CSS/JS vanilla.

---

<div align="center"><sub>Feito para assistir anime do sofá. 🛋</sub></div>