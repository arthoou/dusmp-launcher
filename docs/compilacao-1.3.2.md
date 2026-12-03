# Compilação DUSMP Launcher 1.3.2

Data: 08/11/2026.

## Entrega

Launcher e updater compilados em Release, autocontidos, para Windows x64 e Linux x64. Versão dos dois projetos atualizada para 1.3.2. Foi usado o publicador existente com a chave de assinatura original, sem gerar ou trocar a confiança das instalações atuais.

Pasta de envio atualizada: `/home/arthu/Documentos/codex & claude/apps/dusmp-launcher/site`.

- `manifest.json`: envelope assinado ECDSA P-256/SHA-256.
- `DUSMP-Launcher-1.3.2-linux-x64.tar.gz`: 81741221 bytes; SHA-256 `f657df3a4be9c24fd72fbae889792fccab22babbade047e11f56a12ad5db4204`.
- `DusmpLauncher.exe`: 81599056 bytes; SHA-256 `aa43cafbecb7e753d9ca4f02f1bde171b85c527f2d3a97b44684e4a9a6983efa`.

Versão mínima preservada: 1.2.0. Atualização obrigatória: não. O pacote Linux inclui launcher, updater, instalador por usuário, ícone e instruções. O EXE Windows é a distribuição portátil produzida pelo fluxo existente; não foi gerado um instalador IExpress.

## Verificações

- Quatro publicações .NET concluídas: launcher/updater para Linux/Windows.
- Cabeçalhos ELF/PE e versão 1.3.2 conferidos pelo publicador. Comando de versão Linux executado com sucesso; Windows não foi executado nativamente.
- Assinatura do manifesto, tamanhos e hashes validados antes da troca e novamente nos arquivos copiados para site/.
- 27 testes de distribuição/assinatura passaram.
- O comando `bash checks/run-all.sh --no-publish` terminou com falhas em três verificações funcionais do código recebido: `ui-startup` espera nomes antigos como "low 8gb", mas a localização atual retorna "Básico 8 GB"; `ExternalDetection` rejeita a lista atual de adaptadores gerenciáveis; `JvmPresets` tenta selecionar o perfil legado `default`, que o fluxo atual recusa. Essas falhas não foram corrigidas ou ocultadas nesta entrega de compilação. Os demais grupos desse comando passaram.

O comportamento do produto foi preservado nesta entrega; os arquivos de produção alterados foram os metadados de versão dos dois projetos. Foram adicionadas as notas e este relatório.

## Publicação e recuperação

Os arquivos são um pacote local para enviar pelo painel do site, no formato que já existia em site/. Não houve envio ao domínio público nem alteração de manifesto estável no servidor. Enviar manifesto e os dois downloads como um conjunto. Não modificar o JSON assinado manualmente.

Backup completo da pasta site anterior: `/home/arthu/.cache/dusmp-release-backups/site-1.3.1-1794146110700`.

Log da preparação: `/tmp/dusmp-1.3.2-BiWLCsu5/prepare.log` (pasta temporária; uma cópia está em docs/build-1.3.2.log).
