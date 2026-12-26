# MIDIATV — app nativo (Windows)

Janela nativa com a interface do MIDIATV + ícone na bandeja. Substitui a experiência
do `Iniciar MIDIATV.cmd` (que continua intacto na raiz) por um aplicativo de verdade,
sem janela de console.

## O que ele faz
- **Setup automático de dependências**: na primeira execução (ou pelo menu
  "Dependências…"), checa o que falta e baixa/instala **portátil, dentro de `tools/`**:
  Node.js, ffmpeg com Vulkan/libplacebo e o Castor (`npm install`). Sem mexer no sistema.
- Sobe o **Castor** (`castor.exe media-server` :8410 e `api-server` :8091) escondido,
  só se as portas não estiverem já no ar.
- Sobe o **servidor Node** (`node server.mjs` :8090) escondido, com **auto-restart**
  (reinicia 2s após parar) e **auto-restauração** do `server.mjs` via git se sumir.
  Se já houver um servidor na 8090 (ex.: o `.cmd` aberto), usa a instância existente.
- Abre uma **janela WebView2** com a mesma página do remote do celular
  (`http://localhost:8090`). O remote do celular continua igual.
- **Bandeja**: clique duplo abre a janela; menu = Mostrar janela, Abrir no navegador,
  Dependências…, Reiniciar servidor, Sair. Fechar a janela só esconde na bandeja
  (servidor continua). **Sair** derruba o servidor e o Castor que ele iniciou.
- Instância única (mutex): abrir de novo avisa que já está aberto.
- Log em `%LOCALAPPDATA%\MIDIATV\app.log`.

## Dependências (Setup)
O que o MIDIATV precisa pra rodar e como o Setup resolve (tudo portátil em `tools/`):
| Componente | Pra quê | Fonte |
|---|---|---|
| Node.js | roda o `server.mjs` | nodejs.org (zip win-x64) → `tools/node/` |
| ffmpeg + ffprobe (Vulkan/libplacebo) | melhoria Anime4K | BtbN/FFmpeg-Builds (win64-gpl) → `tools/ffmpeg/` |
| Castor | envia pra TV (DLNA/Chromecast) | `npm install` (`@castor-dev/cli`) |
| git (opcional) | auto-restauração do `server.mjs` | se ausente, só degrada a resiliência |

O servidor prefere o ffmpeg de `tools/ffmpeg` (`toolBin`); o app usa o node de
`tools/node` e põe `tools/` na frente do PATH do processo filho. Se já houver
Node/ffmpeg no sistema, o Setup reaproveita e não baixa de novo.

Todas as funções do app web (cast, Anime4K, fila, dublado/legendado, melhoria de
arquivos locais, histórico, etc.) vêm do `server.mjs`/`index.html` — o app nativo é
o gerenciador + janela, não uma reimplementação.

## Rodar
Execute `dist\MIDIATV.exe` (ou o atalho **MIDIATV** na área de trabalho).
Requer o runtime **.NET 10 Desktop** (já instalado nesta máquina) e o **WebView2 Runtime**.

## Compilar / publicar
```cmd
dotnet publish app\MIDIATV.csproj -c Release -r win-x64 --self-contained false ^
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o dist
```
Para um exe que roda sem .NET instalado (maior, ~150 MB), troque `--self-contained false`
por `--self-contained true`.

O ícone (`app.ico`) é gerado por `make-icon.ps1` (System.Drawing, multi-tamanho).

## Estrutura
- `Program.cs` — entry point + instância única.
- `MidiContext.cs` — bandeja + janela + acha a raiz do projeto (sobe a partir do exe até `server.mjs`).
- `Services.cs` — sobe/supervisiona Castor e Node (portas, auto-restart, git restore, kill da árvore ao sair; prefere node/ffmpeg de `tools/`).
- `MidiForm.cs` — janela WebView2 (fecha → esconde na bandeja).
- `Setup.cs` — checa dependências e baixa/instala portátil (Node, ffmpeg, Castor) em `tools/`.
- `SetupForm.cs` — tela de dependências (status + "Instalar automaticamente" + log).