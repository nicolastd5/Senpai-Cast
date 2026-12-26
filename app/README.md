# MIDIATV — app nativo (Windows)

Janela nativa com a interface do MIDIATV + ícone na bandeja. Substitui a experiência
do `Iniciar MIDIATV.cmd` (que continua intacto na raiz) por um aplicativo de verdade,
sem janela de console.

## O que ele faz
- Sobe o **Castor** (`castor.exe media-server` :8410 e `api-server` :8091) escondido,
  só se as portas não estiverem já no ar.
- Sobe o **servidor Node** (`node server.mjs` :8090) escondido, com **auto-restart**
  (reinicia 2s após parar) e **auto-restauração** do `server.mjs` via git se sumir.
  Se já houver um servidor na 8090 (ex.: o `.cmd` aberto), usa a instância existente.
- Abre uma **janela WebView2** com a mesma página do remote do celular
  (`http://localhost:8090`). O remote do celular continua igual.
- **Bandeja**: clique duplo abre a janela; menu = Mostrar janela, Abrir no navegador,
  Reiniciar servidor, Sair. Fechar a janela só esconde na bandeja (servidor continua).
  **Sair** derruba o servidor e o Castor que ele iniciou.
- Instância única (mutex): abrir de novo avisa que já está aberto.
- Log em `%LOCALAPPDATA%\MIDIATV\app.log`.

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
- `Services.cs` — sobe/supervisiona Castor e Node (portas, auto-restart, git restore, kill da árvore ao sair).
- `MidiForm.cs` — janela WebView2 (fecha → esconde na bandeja).