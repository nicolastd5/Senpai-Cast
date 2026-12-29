# Senpai Cast

**Português** | [English](README.en.md)

Cole o link de um episódio no PC e assista na TV. O celular vira o controle remoto e, se você quiser, a placa de vídeo melhora a imagem com [Anime4K](https://github.com/bloc97/Anime4K) antes de enviar.

Funciona no Windows, com TVs DLNA e Chromecast, tudo dentro da sua rede de casa.

![Tela principal com o campo do link, os já assistidos, a fila e o tocador embaixo. Dados de exemplo.](docs/screenshot.png)

## O que ele faz

- **Passa na TV a partir de um link.** Aceita links diretos de vídeo e páginas com player. Sites novos são avaliados por agentes (lista de episódios, links diretos e players em iframe — JSON ou jwplayer, com as legendas em vários idiomas quando houver — testando um a um até o vídeo abrir): se der para listar e tocar os episódios, entram sozinhos na lista de suportados (seção “Sites suportados”, também avaliável na hora). Em outras páginas, o Castor tenta achar o vídeo sozinho.
- **Melhora a imagem.** Você escolhe a qualidade (720p a 4K, ou até 1080p na TV) e o método: **Anime4K**, rápido e fiel ao desenho, ou **Real-ESRGAN**, que limpa muito mais a imagem e leva de 45 minutos a 3 horas por episódio numa RTX 2060.
- **Começa antes de terminar.** Com o Anime4K, o episódio abre depois de uma pequena folga e o resto é melhorado enquanto você assiste.
- **Mostra o que está acontecendo.** Da busca do episódio ao envio para a TV, cada passo aparece na tela na hora, e a melhoria mostra a porcentagem e quanto tempo falta.
- **Acompanha a TV.** Pausou pelo controle da própria TV? O aplicativo mostra a pausa e a posição certa. Se o Castor cair no meio, ele é reaberto sozinho.
- **Assiste no próprio PC.** No aplicativo, **Assistir no PC** melhora o episódio do site e abre no player, sem usar a TV. O player tem tela cheia de verdade, que cobre até a barra do Windows.
- **Prepara o próximo episódio.** A fila processa o seguinte enquanto o atual passa e avança sozinha.
- **Escolhe dublado ou legendado**, quando o episódio tem os dois.
- **Grava a legenda no vídeo.** Legendas embutidas em MKV aparecem em qualquer TV.
- **Passa os vídeos que já estão no PC.** Na TV ou no player do aplicativo, com a imagem original, melhorada enquanto você assiste ou só depois de pronta. Também entram na fila. Se preferir guardar, salva uma cópia em 1080p, 1440p ou 4K na pasta `melhorados`, ao lado do original.
- **Compara antes e depois.** O player do aplicativo mostra o original e o melhorado lado a lado, sincronizados.
- **Lembra o que você viu.** O histórico repete um episódio com um toque, e os já melhorados tocam na hora. O link do anime fica salvo no campo, e a lista de episódios marca os já vistos e o último.
- **Cabe bem no celular.** Lá, a tela vira abas (Na TV, Fila, Assistidos e Mais), com as opções recolhidas.
- **Fala português e inglês.** Começa no idioma do aparelho, e dá para trocar no topo da página (no celular, em **Mais**). Cada aparelho guarda o seu, e as janelas do aplicativo acompanham a página do PC.
- **Navega pelos sites no próprio aplicativo.** O botão **Navegar** abre um navegador dentro da janela com bloqueador de anúncios: listas de hosts, EasyList e AdGuard (baixadas e guardadas no PC, atualizadas a cada 7 dias), popups e redirects de anúncio bloqueados, overlays escondidos e a rolagem presa por anúncio destravada. O bloqueio pode ser desligado na própria barra (fica salvo). Achou o anime ou o episódio? **Usar este link** manda o endereço para o Senpai Cast como se você tivesse colado.

## Do que você precisa

| Item | Para quê |
|---|---|
| Windows 10 ou 11, 64 bits | Rodar o aplicativo |
| [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) | Mostrar a janela (o Windows 11 já traz) |
| Placa de vídeo com Vulkan | Só para melhorar a imagem |
| TV DLNA ou Chromecast | Na mesma rede do PC |

O aplicativo baixa sozinho o ffmpeg, o Castor e o Node.js na primeira execução, se faltarem.

A melhoria de imagem grava o vídeo com a placa NVIDIA, a AMD ou o processador, o primeiro que funcionar nessa ordem. Placas Intel usam o processador, que pode ser mais lento. A tela mostra o que está em uso durante a melhoria. **O caminho da AMD ainda não foi testado em uma placa de verdade:** se você tem uma, conte como foi nas [issues](https://github.com/nicolastd5/Senpai-Cast/issues).

## Instalar

Baixe o [`SenpaiCast-Setup.exe`](https://github.com/nicolastd5/Senpai-Cast/releases/latest/download/SenpaiCast-Setup.exe) e abra. Não precisa de administrador.

O instalador não tem assinatura digital paga, então o Windows pode mostrar "O Windows protegeu o computador". Se você baixou desta página, clique em **Mais informações** e em **Executar assim mesmo**.

Prefere sem instalador? Baixe o [`SenpaiCast-win-x64.zip`](https://github.com/nicolastd5/Senpai-Cast/releases/latest/download/SenpaiCast-win-x64.zip), extraia em uma pasta sua, como `C:\SenpaiCast`, e abra `dist\SenpaiCast.exe`. Evite `Arquivos de Programas`, onde o aplicativo não consegue se atualizar.

Na primeira vez:

1. A tela **Dependências** mostra o que falta e instala na pasta `tools/`, sem mexer no resto do sistema.
2. Crie uma senha de 4 números.
3. Clique em **Usar o celular** e aponte a câmera para o QR code. O celular precisa estar na mesma Wi-Fi.

Se o Windows perguntar sobre o firewall, libere só para **redes privadas**.

### Atualizações

O aplicativo procura versões novas a cada 30 minutos (a primeira vez, um minuto depois de abrir) e baixa em segundo plano. A troca acontece quando você sai, ou na hora se você clicar no aviso (isso para o que estiver passando). Senha, histórico, cache e `config.yaml` são mantidos. Se algo falhar, a versão anterior volta.

### Compilar

Com o [SDK do .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0):

```powershell
git clone https://github.com/nicolastd5/Senpai-Cast.git
cd Senpai-Cast
dotnet publish app\SenpaiCast.csproj -c Release -r win-x64 --self-contained false -o dist
.\dist\SenpaiCast.exe
```

Mantenha a pasta `dist` dentro do projeto: o executável procura ali perto a interface e os filtros do Anime4K. Uma cópia do git não se atualiza sozinha, para não sobrescrever o seu código: use `git pull` e compile de novo.

### Modo Node (alternativo)

O mesmo servidor existe em Node.js (22 ou mais novo) como alternativa, escolhida pelo menu da bandeja do aplicativo (**trocar servidor embutido↔Node**). O `server.mjs` continua na raiz como referência/fallback desse modo; o player nativo fica só no aplicativo.

## Como usar

Em **Na TV**, cole o link e escolha **Passar na TV** ou **Pôr na fila**. Se o link for de uma série, a lista de episódios aparece em seguida. Passar algo na hora esvazia a fila. O tocador fica embaixo no PC e no topo no celular.

Em **Arquivos do PC**, clique em um vídeo e escolha: **Passar na TV**, **Assistir no PC**, **Pôr na fila** ou **Salvar cópia melhorada**. Nas opções, desmarque **Melhorar imagem ao assistir** para ver o original, ou **Começar antes de terminar** para esperar a melhoria inteira.

No aplicativo, **Navegar** abre os sites dentro da janela (com bloqueador de anúncios, que pode ser desligado na barra). Na página do anime ou do episódio, **Usar este link** devolve o endereço ao campo de link e já segue como se você tivesse colado.

Fechar a janela só a esconde perto do relógio. Para encerrar, use **Sair** no menu do ícone ou no botão **Menu** da janela.

## Segurança

O projeto foi feito para a rede de casa. **Não abra as portas dele para a internet.**

- A senha protege a interface (porta 8090) e há limite de tentativas.
- A API do Castor (porta 8091) não pede senha, mas só atende o próprio PC.
- A porta 8410 entrega à TV o vídeo que está passando. A conexão é HTTP, sem criptografia: evite usar em Wi-Fi pública ou compartilhada.
- Senha, histórico e cache ficam só no seu PC, fora do git.

## Como funciona

```
celular ou PC ──> servidor (8090) ──> Castor (API 8091, vídeo 8410) ──> TV
                       │
                       └──> ffmpeg + Anime4K ──> vídeo melhorado
```

| Caminho | O que é |
|---|---|
| `index.html` | A interface inteira, para PC e celular |
| `app/` | Aplicativo Windows em C# ([detalhes](app/README.md)) |
| `app/Server/` | Servidor padrão, dentro do aplicativo |
| `server.mjs` | O mesmo servidor em Node.js, para o modo Node alternativo do app |
| `anime4k/` | Filtros do Anime4K |
| `config.yaml` | Portas do Castor |

## Sobre o conteúdo

O Senpai Cast não hospeda nem distribui vídeos e não tem ligação com nenhum site. Quem escolhe os links é você: use com conteúdo que você tem direito de assistir. Serviços com proteção DRM, como Netflix e Crunchyroll, não funcionam.

## Créditos

O Senpai Cast junta o trabalho de outros projetos de código aberto. O essencial é mérito deles:

| Projeto | Autoria | O que faz aqui | Licença |
|---|---|---|---|
| [Anime4K](https://github.com/bloc97/Anime4K) | bloc97 | Os filtros que melhoram a imagem | MIT |
| [Real-ESRGAN](https://github.com/xinntao/Real-ESRGAN) e [Real-ESRGAN-ncnn-vulkan](https://github.com/xinntao/Real-ESRGAN-ncnn-vulkan) | Xintao Wang | O segundo método de melhoria, baixado na primeira vez que é usado | BSD 3-Clause e MIT |
| [Castor](https://github.com/stupside/castor) | stupside | Acha o vídeo nas páginas e envia para a TV | MIT |
| [FFmpeg](https://ffmpeg.org/) | Equipe do FFmpeg | Lê, converte e grava os vídeos | LGPL/GPL |
| [libplacebo](https://github.com/haasn/libplacebo) | Niklas Haas e colaboradores | Roda os filtros na placa de vídeo | LGPL 2.1 |
| [FFmpeg-Builds](https://github.com/FFmpeg-Builds/FFmpeg-Builds) | BtbN | O FFmpeg pronto para Windows que o aplicativo baixa | MIT (scripts), GPL (versão baixada) |
| [LibVLC](https://www.videolan.org/vlc/libvlc.html) e [LibVLCSharp](https://github.com/videolan/libvlcsharp) | VideoLAN | O player que assiste e compara | LGPL 2.1 |
| [qrcode-generator](https://github.com/kazuhikoarase/qrcode-generator) | Kazuhiko Arase | O QR code para abrir no celular | MIT |
| Listas de filtros: [AdGuard DNS](https://github.com/AdguardTeam/AdGuardSDNSFilter), [EasyList](https://easylist.to/), [EasyPrivacy](https://easylist.to/), [StevenBlack hosts](https://github.com/StevenBlack/hosts) e [Peter Lowe](https://pgl.yoyo.org/adservers/) | AdGuard, EasyList, Steven Black, Peter Lowe e colaboradores | O bloqueio de anúncios do navegador embutido (baixadas no PC; cada lista segue a própria licença) | CC BY-SA / LGPL (conforme a lista) |

O aplicativo também usa [.NET](https://dotnet.microsoft.com/) e [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/), da Microsoft, e [Node.js](https://nodejs.org/), da OpenJS Foundation.

## Licença

O código do Senpai Cast usa a licença [MIT](LICENSE). Os filtros do Anime4K (`anime4k/`) e o `qrcode.js` estão incluídos no repositório com os avisos originais dos autores. Os demais projetos são baixados na instalação e seguem as próprias licenças.
