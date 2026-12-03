# DUSMP Launcher para macOS

**Situação (30/11/2026):** versão 1.3.6, compilada e testada no Linux. **Nunca foi aberta em um Mac**: o primeiro teste de verdade é o seu.

## Instalar (Mac Intel, macOS 26 Tahoe)

Arquivo: `dist/macos-x64/DUSMP-Launcher-1.3.6-macos-x64.zip` (precisa de macOS 14 ou mais novo).

1. Descompacte e arraste **DUSMP Launcher** para a pasta Aplicativos. Deixe lá: um app aberto direto da pasta Downloads roda de uma cópia só de leitura e não consegue se atualizar.
2. Abra o app uma vez. O macOS vai bloquear, porque o app não é assinado pela Apple.
3. Ajustes do Sistema > Privacidade e Segurança > role até o fim > **Abrir Mesmo Assim**. Se disser que o app está "danificado": `xattr -dr com.apple.quarantine "/Applications/DUSMP Launcher.app"`.
4. Se não abrir, rode no Terminal e me mande o que aparecer: `"/Applications/DUSMP Launcher.app/Contents/MacOS/DusmpLauncher"`

Contas, configurações e o Minecraft ficam em `~/Library/Application Support/DusmpLauncher`.

## Intel, Apple Silicon e "universal"

- **Intel (x64)** é o que você precisa. O mesmo app roda nos Macs com chip M pelo Rosetta 2, só um pouco mais lento.
- **Apple Silicon (arm64)** nativo: `packaging/macos/build-macos.sh arm64`. Não vale gerar agora, porque o macOS recusa programas arm64 sem assinatura e eu não consigo assinar daqui.
- **Universal** junta as duas versões em um app, e quem faz isso é o `lipo`, que só existe no macOS. Na prática o Intel já serve nos dois.
- Para macOS 12 e 13 existe `packaging/macos/build-macos.sh x64 --macos12`, com uma versão mais antiga do WebView que não foi testada em lugar nenhum. O Tahoe não precisa dela.

## O que o app faz no Mac

| Recurso | Como funciona | Testado |
|---|---|---|
| Atualização automática | Lê o manifesto assinado `stable-macos.json`, baixa o zip, confere o hash, desempacota ao lado do app e um script troca o app depois que o launcher fecha. Se a versão nova não confirmar que abriu em 60 s, o script volta a antiga e não tenta a mesma versão de novo. | Se o app estiver em uma pasta que não pode ser alterada (ou rodando do Downloads), o launcher abre normalmente, avisa o motivo e não bloqueia, a menos que a versão seja obrigatória. Se a troca falhar, o launcher antigo é reaberto. | Sim, no Linux, com o servidor simulado e o script de troca |
| Início com o sistema | Um item de login em `~/Library/LaunchAgents/online.dusmp.launcher.plist`. O macOS pode pedir para permitir em Ajustes > Geral > Itens de Início. | Só o arquivo gerado |
| Ícone na barra de menus | Pelo runtime do Objective-C: abrir o launcher, verificar atualizações, status, configurações e sair. Não tem Dock. | **Não**: não dá para rodar sem um Mac |
| Avisos | Pelo `osascript`, e aparecem como "Editor de Script". | Só o texto gerado |
| Java | Se o Mac não tiver Java, o launcher baixa o dele sem abrir o aviso de "instalar Java" do macOS. | Só compila |
| Launchers externos | Detecta Prism, PolyMC, MultiMC, Minecraft Launcher, Modrinth e CurseForge instalados em `/Applications` ou `~/Applications`, com os dados em Application Support. | Sim, no Linux, com pastas simuladas |
| Copiar e colar (Cmd+C, Cmd+V) | O WebView usado (Photino 4) tem o menu Editar nativo. | Não |

Se o ícone da barra de menus causar problema, `DUSMP_NO_TRAY=1` o desliga e as atualizações continuam. O ícone mora no processo de segundo plano, então se ele travar o launcher continua abrindo normal.

## Publicar uma versão para Mac

A atualização do Mac usa um manifesto separado (`stable-macos.json`), porque os launchers de Windows e Linux exigem que o `stable.json` tenha exatamente os dois arquivos deles.

```bash
packaging/macos/build-macos.sh x64
node packaging/release/release.cjs prepare-macos --version 1.3.7 \
  --zip dist/macos-x64/DUSMP-Launcher-1.3.7-macos-x64.zip \
  --output-dir dist/macos-release --notes-file docs/release-notes.txt
```

Isso confere o conteúdo do zip, assina e grava `stable-macos.json` e `macos/<versão>/macos-x64/<zip>`. **Depois copie os dois para `data/launcher-releases/` no servidor.** O servidor precisa do código novo (`server/lib/launcher-releases.cjs` e `release-manifest.cjs` do site) para servir esses caminhos. Sem isso o Mac simplesmente não acha atualização, e Windows e Linux seguem iguais.

A versão 1.3.6 já está em `dist/macos-release/`, assinada. Como é a mesma do zip de instalação, ela só serve para o Mac saber qual é a mais nova.

## O que ainda não funciona no Mac

- Não é assinado nem notarizado pela Apple, daí o passo de abrir pela primeira vez.
- Launchers jar (SKLauncher, TLauncher, ATLauncher) não são detectados.
- Instalar em pasta que o usuário não pode escrever (ou rodar direto do Downloads) desliga a atualização automática.
