# Página do celular: mandar vídeos de sites para a TV

## Para quê
Assistir animes, filmes e outros vídeos na TV Samsung (QN90D), escolhendo e controlando pelo celular ou pelo PC, tudo dentro da rede de casa.

- **Arquivos do PC:** ficam com o Jellyfin (app na TV, controle pelo celular). Nada a programar.
- **Vídeos de sites:** esta página. O Castor acha o vídeo e envia para a TV.

## O que aparece na tela
```
+------------------------------+
|  MIDIATV      TV conectada   |
|  [ cole o link do vídeo    ] |
|  [     Enviar para a TV    ] |
|                              |
|  Tocando: exemplo.com        |
|  12:31 ----o---------- 24:00 |
|   [-10s]  [Pausar]  [+30s]   |
|          [ Parar ]           |
|                              |
|  Abrir o Jellyfin            |
+------------------------------+
```
Mensagens claras quando algo falha: TV desligada, vídeo não encontrado, vídeo protegido.

## Regras
- Só na rede de casa. Nada é aberto para a internet.
- Pede uma senha de 4 números, que você escolhe na primeira abertura, feita no próprio PC.
- Só aceita links `http` e `https`.
- Áudio e legenda: português primeiro, depois a opção padrão do vídeo.
- Imagem em até 1080p por padrão (padrão do Castor).

## Fora do escopo
- Netflix, Crunchyroll e outros com DRM: usar os apps da TV.
- Catálogo ou busca de sites: a página só recebe links.
- Acesso fora de casa.
- Espelhar o navegador inteiro: extra para depois, com Go2TV.

## Caminhos considerados
1. **Jellyfin + Castor + página (escolhido).** Catálogo completo para arquivos e links pelo celular. São dois programas.
2. **Só Go2TV.** Um programa só, mas sem catálogo com capas.
3. **Tudo feito do zero.** Muito mais código para refazer o que já existe.

## Como é feito
- Um servidor pequeno em Node, sem bibliotecas extras, e uma página HTML.
- Ele liga o Castor e repassa os comandos. As senhas internas do Castor nunca chegam ao celular.
- Portas abertas só para a rede privada: `8096` (Jellyfin), `8090` (página), `8410` (o vídeo que a TV busca). As outras portas do Castor aceitam só o próprio PC.
- Um atalho liga tudo.

## Como saber que ficou pronto
- Sem a senha, nenhum comando funciona.
- Um vídeo de teste livre toca na TV; pausar, avançar e parar funcionam pelo celular.
- Link inválido e TV desligada mostram um aviso, sem travar.
