# Sistema de atualização do launcher externo

Como o DUSMP mantém o modpack atualizado em launchers de terceiros, e o que mudou em 08/11/2026.

**Situação:** implementado e testado no Linux. As builds estão em `dist/`, mas ainda não foram publicadas em `site/`. O Windows real não foi testado.

## O que "launcher externo" significa aqui

É o **perfil do DUSMP dentro de outro launcher**: os mods, as configs e o mod de aviso que ficam na instância do Prism, por exemplo.

O programa do Prism, Modrinth etc. **não é atualizado nem substituído pelo DUSMP**. Cada um desses programas tem atualização própria.

| Situação | Launchers |
|---|---|
| Perfil sincronizado automaticamente | Prism, PolyMC, MultiMC, Minecraft Launcher, Modrinth App, CurseForge |
| Apenas detectados | ATLauncher, GDLauncher, SKLauncher, TLauncher |

Os perfis gerenciados ficam registrados em `installations.json`, na pasta de dados do launcher.

## Um perfil por edição

Islands e Pre-DUSMP usam versões do Minecraft e mods diferentes, então cada edição tem o próprio perfil.

- Prism, PolyMC e MultiMC ganham uma instância como `DUSMP-pre-dusmp`. O Minecraft Launcher ganha pasta e perfil próprios.
- Um perfil criado antes desta mudança mantém a pasta, como `DUSMP`, e continua com a edição em que foi registrado.
- Ao trocar de edição, o launcher usa o perfil dessa edição. Se não existir, cria um no mesmo launcher.
- O DUSMP não consegue criar perfis no Modrinth e no CurseForge, então pede para o jogador escolher um. Um perfil registrado para outra edição é recusado.
- O agente sincroniza cada perfil com a própria edição.

## Visão geral

São dois processos que usam o mesmo código de atualização:

```text
Janela (DusmpLauncher)              Agente (DusmpLauncher --background)
 - interface e jogo                  - ícone na bandeja
 - verifica ao ficar pronta          - verifica ao entrar na sessão
   e a cada 30 min                     e a cada 30 min
          |                                       |
          +------------> UpdateCoordinator <------+
                                  |
              +-------------------+-------------------+
              |                                       |
    LauncherUpdateService                     BackgroundUpdater
    launcher: manifesto assinado,             modpack e perfis externos
    troca do executável e rollback
```

O agente é o mesmo executável da janela, então recebe as atualizações assinadas junto com ela. Quando ativado, o agente continua após fechar a janela. "Sair" na bandeja encerra os dois.

## Ciclo de uma atualização

1. **Conexão.** Consulta `/health`. Se falhar e o nome do servidor resolver, o erro é "servidor indisponível". Se não resolver, é "sem internet".
2. **Launcher principal.** Lê o manifesto assinado e compara as versões. Uma falha aqui não impede o passo seguinte.
3. **Modpack.** Para cada edição em uso, busca o manifesto e baixa só o que falta, conferindo o SHA-256. O download vai para a instância do próprio DUSMP.
4. **Perfis externos.** Copia dessa instância para cada perfil registrado da mesma edição.
5. **Resultado.** Grava o status, atualiza a bandeja e avisa o jogador só quando houver atualização concluída ou problema que exija ação.

## Regras da cópia para o perfil externo

Implementadas em `ExternalLauncherManager.SyncManagedFilesAsync`:

- **Sem download repetido:** o arquivo só é recopiado se tamanho ou SHA-256 divergirem. Tamanho, data e hash ficam guardados para evitar recalcular.
- **Reparo:** arquivo faltando ou alterado é restaurado na próxima verificação.
- **Troca segura por arquivo:** copia para um temporário, confere o hash e só então substitui.
- **Mod desativado continua desativado:** um `.disabled` feito pelo jogador nunca é trocado por um mod ativo.
- **Configs do jogador:** arquivos marcados como "gravar uma vez" e perfis de desempenho não são sobrescritos. Se o pack mudar um perfil que o jogador editou, Prism e similares registram conflito em vez de apagar a edição.
- **Links simbólicos** são recusados no caminho do perfil.

## Quem atualiza em cada cenário

| Cenário | O que acontece |
|---|---|
| Computador ligou | O agente inicia e verifica depois de 20 s se as atualizações em segundo plano e a opção Iniciar com o sistema estiverem ativadas |
| Jogador nunca usa o launcher externo | O launcher principal se atualiza sozinho, sem depender de perfil externo |
| Agente já atualizou e a janela abre | A janela confere tudo; só corrige se houver divergência |
| Versão nova com a janela aberta | A janela verifica a cada 30 min e aplica no modpack e nos perfis |
| Launcher novo com a janela aberta | Só aparece como disponível. Instala pelo botão, ou o agente instala quando a janela fechar |
| Launcher externo aberto direto | O mod compara a versão e avisa. Se ativado, o agente atualiza na próxima verificação após o jogo e o launcher fecharem. O jogador também pode abrir o DUSMP para atualizar. |

## Proteção contra conflito

| Trava ou verificação | Função |
|---|---|
| `updates/agent.lock` | Permite um único agente |
| `updates/instance.lock` | Fica com a janela. O agente também a segura durante um ciclo |
| `updates/update-run.lock` | Impede duas atualizações ao mesmo tempo |
| Comando `yield` | A janela pede a vez, o agente cancela e libera. No teste a janela abriu em 2 s |
| Minecraft ou outro launcher aberto | A atualização é adiada e tentada de novo em 5 min |

A checagem de Minecraft usa os argumentos do processo (`Core/MinecraftProcesses.cs`), então outros programas Java não bloqueiam mais.

## Falhas e novas tentativas

| Problema | Comportamento |
|---|---|
| Sem internet ou servidor fora | Continua rodando; tenta em 2, 5, 15, 30 e 60 min |
| Download cortado | Falha antes de tocar no perfil e retoma depois |
| Arquivo corrompido | Descartado; a versão atual fica como está |
| Disco cheio, sem permissão, integridade | Notifica uma vez por problema |
| Atualização do launcher não inicia | A transação existente restaura a versão anterior e não insiste na mesma versão |
| Processo morto no meio | A trava é liberada e o próximo início funciona |

## Onde ficam as coisas

| Item | Local |
|---|---|
| Código novo | `src/DusmpLauncher/Background/` |
| Status compartilhado | `<dados>/updates/status.json` |
| Log do agente | `<dados>/logs/agent.log` (gira em 2 MB) |
| Início automático no Linux | `~/.config/autostart/dusmp-launcher.desktop` |
| Início automático no Windows | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, valor `DUSMP Launcher` |
| Opções | `backgroundUpdatesEnabled` e `startWithSystem` em `config.json`. Ative as atualizações em segundo plano durante a configuração inicial ou em Configurações → Sistema. |

No Linux, o ícone depende de `libayatana-appindicator3` ou `libappindicator3`. No GNOME também é preciso a extensão AppIndicator. Quando ativado, o agente segue rodando sem bandeja e pode ser controlado em Configurações → Sistema.

## O que foi feito

**Já existia e foi reaproveitado:** `BackgroundUpdater`, a cópia para perfis externos, o mod de aviso, o manifesto assinado e a troca do executável com rollback.

**Criado:**

| Arquivo em `Background/` | Função |
|---|---|
| `BackgroundAgent.cs` | Ciclo do agente, comandos, novas tentativas e notificações |
| `UpdateCoordinator.cs` | Ordem única de atualização e registro do resultado |
| `UpdateStatus.cs` | Status compartilhado e tradução de falhas em mensagens |
| `TrayIcon.cs`, `LinuxTrayIcon.cs`, `WindowsTrayIcon.cs` | Bandeja nos dois sistemas e notificações |
| `AutostartManager.cs`, `BackgroundIntegration.cs` | Início automático e ligação da janela com o agente |
| `LocalChannel.cs` | Comandos entre janela e agente |

**Alterado:**

- `BackgroundUpdater` agora devolve o resultado por perfil e não se bloqueia ao ver o próprio agente.
- `UpdateTransaction` consegue voltar da atualização sem abrir janela.
- `LauncherCore`, `WebBridge`, `UiHost` e `Program` ligam tudo isso à janela.
- Configurações ganhou a seção Atualizações, com textos nos 16 idiomas.
- Os instaladores de Linux e Windows registram o início automático, respeitam quem desligou e param o agente antes de substituir arquivos. A tarefa agendada antiga do Windows é removida.
- Os logos dos launchers foram trocados pelos originais (fontes em `THIRD_PARTY_LICENSES-launchers.md`).

## Testado

Testes reais no Linux, com o binário publicado e um servidor local de atualizações:

- Atualização do perfil do Prism sem abrir a janela, sem baixar de novo o que já estava certo.
- Versão nova com o agente rodando.
- Arquivo corrompido e download cortado, mantendo a última versão boa e recuperando depois.
- Servidor fora do ar, sem conexão e agente morto à força.
- Janela restaurando arquivo apagado do perfil.
- Janela abrindo no meio de uma atualização.
- Agente único, fechar a janela mantendo o agente e "Sair" sem deixar processos.
- Menu da bandeja no GNOME, acionado pelo sistema de menus.
- Instalar, reinstalar e opção desligada, em uma pasta pessoal temporária.

## Não verificado e limitações

**Não verificado:**

- **Windows real.** No Wine o agente iniciou e o registro de início automático funcionou, mas a assinatura das atualizações não funciona lá.
- Reinicialização real do computador.
- KDE e a aparência dos três ícones na bandeja.
- Autoatualização do launcher pelo agente de ponta a ponta, que exige publicar uma versão assinada.

**Limitações conhecidas:**

- A troca é segura por arquivo, mas não há transação do perfil inteiro. Se a cópia falhar no meio, o perfil fica misturado até a próxima tentativa.
- Qualquer launcher aberto adia toda a atualização, mesmo que não use o DUSMP.
- O mod de aviso só abre o launcher sozinho no Windows, e procura o caminho padrão de instalação. No Linux ele pede para abrir manualmente.
- O mod de aviso cobre NeoForge 1.21.1 e 1.21.11.
- O check `ExternalDetection` já falhava antes destas mudanças e impede o `run-all.sh` de publicar.
