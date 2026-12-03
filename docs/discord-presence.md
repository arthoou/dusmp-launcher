# Discord Rich Presence

O agente de segundo plano (`--background`) fala com o Discord pelo IPC local (pipe no Windows, socket
unix no Linux e no Mac, incluindo Flatpak e Snap). Não usa token, Node nem a internet.

| Situação | Perfil mostra | Relógio |
|---|---|---|
| Jogo aberto, 1.21.1 | Jogando no DUSMP Islands | desde que o jogo abriu |
| Jogo aberto, 1.21.11 | Jogando no DUSMP Público | desde que o jogo abriu |
| Janela do launcher aberta | No DUSMP Launcher — Parado no launcher | desde que a janela abriu |
| Só o agente | DUSMP Launcher — Em segundo plano | desde que o agente iniciou |

## Configuração (Application ID já embutido: 1577073221214146610)
1. https://discord.com/developers/applications → New Application, nome "DUSMP".
2. Copie o **Application ID** para `PresenceTracker.DefaultApplicationId`
   (ou defina `DUSMP_DISCORD_APP_ID` para testar sem recompilar).
3. Em Rich Presence → Art Assets envie imagens com as chaves `dusmp`, `islands` e `public`.

Faltam só as imagens (passo 3) para o ícone aparecer; o texto e o relógio funcionam sem elas.
Desligar: `"discordPresence": false` no config. O agente fica ativo enquanto a presença estiver ligada,
mesmo com "manter em segundo plano" desmarcado.
