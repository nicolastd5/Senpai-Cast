# Senpai Cast — app nativo (Windows)

Janela nativa com a interface do Senpai Cast + ícone na bandeja. Substitui o antigo
`Iniciar Senpai Cast.cmd` (aposentado) por um aplicativo de verdade, sem janela de console.

## O que ele faz
- **Setup automático de dependências**: na primeira execução (ou pelo menu
  "Dependências…"), checa o que falta e baixa/instala **portátil, dentro de `tools/`**:
  Node.js, ffmpeg com Vulkan/libplacebo e o Castor (`npm install`). Sem mexer no sistema.
- Sobe o **Castor** (`castor.exe media-server` :8410 e `api-server` :8091) escondido,
  só se as portas não estiverem já no ar.
- **Servidor HTTP embutido em C#** (`Server/`, ASP.NET Core) na :8090 — **não precisa
  de Node**. É o padrão. Tem o mesmo contrato de API do `server.mjs`, então a
  `index.html` funciona igual. O **modo Node** (`node server.mjs`, com auto-restart +
  auto-restauração via git) fica como alternativa pelo menu da bandeja.
- Abre uma **janela WebView2** com a mesma página do remote do celular
  (`http://localhost:8090`). O remote do celular continua igual.
- **Bandeja**: clique duplo abre a janela; menu = Mostrar janela, Abrir no navegador,
  **trocar servidor embutido↔Node**, Dependências…, Reiniciar servidor, Procurar atualização, Sair. Fechar a
  janela só esconde na bandeja (servidor continua). **Sair** derruba servidor + Castor.
- Instância única (mutex): abrir de novo avisa que já está aberto.
- Log em `%LOCALAPPDATA%\SenpaiCast\app.log`.

## Dependências (Setup)
O que o Senpai Cast precisa pra rodar e como o Setup resolve (tudo portátil em `tools/`):
| Componente | Pra quê | Fonte |
|---|---|---|
| ffmpeg + ffprobe (Vulkan/libplacebo) | melhoria Anime4K | BtbN/FFmpeg-Builds (win64-gpl) → `tools/ffmpeg/` |
| Castor | envia pra TV (DLNA/Chromecast) | `npm install` (`@castor-dev/cli`) |
| Node.js | só pro **modo Node** (alternativo) | nodejs.org (zip win-x64) → `tools/node/` |
| git (opcional) | auto-restauração no modo Node | se ausente, só degrada a resiliência |

No **modo embutido (padrão)** só ffmpeg + Castor são necessários — o servidor é C#.
O servidor prefere o ffmpeg de `tools/ffmpeg` (`ToolBin`); o modo Node usa o node de
`tools/node` e põe `tools/` na frente do PATH. Se já houver ffmpeg/Node no sistema, o
Setup reaproveita e não baixa de novo.

Todas as funções (cast, Anime4K, fila, dublado/legendado, melhoria de arquivos locais,
histórico, etc.) estão no servidor C# (`Server/`), portadas fielmente do `server.mjs`
— que continua na raiz como referência/fallback do modo Node.

## Rodar
Execute `dist\SenpaiCast.exe` (ou o atalho **Senpai Cast** na área de trabalho).
Requer o runtime **.NET 10 Desktop** e o **WebView2 Runtime**.

## Compilar
```cmd
dotnet publish app\SenpaiCast.csproj -c Release -r win-x64 --self-contained false -o dist
```
Gera em **pasta** (`dist\SenpaiCast.exe` + DLLs + `libvlc\win-x64`). O player usa LibVLC,
que precisa da pasta `libvlc/` ao lado do exe — por isso não é single-file. O target
`RemoveLibVLCx86` descarta o libvlc win-x86 (só usamos x64). Para rodar sem .NET instalado,
troque `--self-contained false` por `true`.

O ícone (`app.ico`) é gerado por `make-icon.ps1` (System.Drawing, multi-tamanho).

## Player nativo
`PlayerForm.cs` (LibVLC): janela separada pra **assistir** qualquer arquivo (MKV/MP4/…) e
**comparar original × melhorado** lado a lado com playback sincronizado (ou A/B). Controles:
espaço = play/pause, ←/→ = ±10s, F = tela cheia, A = alterna A/B. Abre pelo menu "Player…" da
bandeja, pelos botões "Assistir"/"Comparar com o original" nos jobs prontos (via ponte WebView2), ou
`SenpaiCast.exe --player "original.mkv" "melhorado.mp4"` (1 arquivo = assistir, 2 = comparar).

## Estrutura
- `Program.cs` — entry point + instância única.
- `MidiContext.cs` — bandeja + janela + acha a raiz do projeto (sobe a partir do exe até `server.mjs`).
- `CastorFix.cs` — desliga a troca de qualidade no meio do vídeo do Castor 2.6.1 (deixava a TV preta por 1 s); confere o hash antes.
- `L.cs` — idioma das janelas (português/inglês): segue o da página, que avisa ao abrir, e fica em `%LOCALAPPDATA%\SenpaiCast\language.txt`. Na página, os textos ficam no dicionário `EN` da `index.html`, que também traduz as mensagens dos servidores; texto novo sem tradução faz o `server.test.mjs` falhar.
- `Services.cs` — sobe/supervisiona Castor e o modo Node (portas, auto-restart, git restore, kill da árvore; prefere node/ffmpeg de `tools/`).
- `MidiForm.cs` — janela WebView2 (fecha → esconde na bandeja; ponte pra abrir o player) e o painel **Navegar**: segundo WebView2 com barra própria (endereço, voltar/avançar, recarregar, "Usar este link", "Fechar" e o toggle "Bloquear anúncios" salvo em `%LOCALAPPDATA%\SenpaiCast\adblock.txt`), bloqueio de popups/redirects/permissões/downloads e injeção do CSS cosmético + script anti-overlay.
- `AdBlock.cs` — motor do bloqueador do painel Navegar: parser de listas (hosts `0.0.0.0 dominio`, `||dominio^`, exceções `@@`, `$third-party`, tipos de recurso, `domain=` e cosméticos `##seletor`) e o cache das listas (AdGuard DNS, StevenBlack, Peter Lowe, EasyList, EasyPrivacy) em `%LOCALAPPDATA%\SenpaiCast\adblock` (atualiza a cada 7 dias; há uma lista mínima embutida pros primeiros segundos/sem internet).
- `Updater.cs` — baixa versões novas do GitHub para `.update/` e troca os arquivos com o app fechado (desfaz se falhar). Teste: `dotnet run tests/updater.cs`.
- `PlayerForm.cs` — player nativo LibVLC (assistir + comparar original × melhorado).
- `Setup.cs` — checa dependências e baixa/instala portátil (ffmpeg, Castor, Node) em `tools/`.
- `SetupForm.cs` — tela de dependências (status + "Instalar automaticamente" + log).
- `Server/` — **servidor HTTP embutido em C#** (porte do `server.mjs`): `Auth`, `History`,
  `Castor` (protocolo Connect + Watch), `Resolvers` (acha o vídeo a partir do link),
  `Enhancer` (Anime4K/ffmpeg/cache/HLS), `LocalEnhancer`, `Queue`, `MidiServer` (rotas ASP.NET Core).