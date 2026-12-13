# N9 — Instalador, Manutenção e QA

**Estado:** Não iniciada. **Checkpoint:** CP9. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Produto empacotado em instalador Windows `.exe` independente com assistente inicial, gestão completa de manutenção/atualizações/logs/backup/diagnóstico/desinstalação e validação integral de privacidade, segurança e qualidade (`D21`, `D22`, `D24`, `D25`, `D26`).

**Pré-requisito:** CP8 aprovado (`N8` concluída).

## Subfases
- [ ] **N9.1** Implementar telas e fluxos de manutenção no `Tray`/`Service`: diagnóstico automático, teste individual das integrações, consumo do próprio bot, visualização e limpeza automática de logs antigos, backup/restauração de configurações e exportação de pacote de diagnóstico **sanitizado sem credenciais** (`D21`).
- [ ] **N9.2** Implementar verificador automático de atualizações, exibição de notas de versão (changelog), atualização em um clique após confirmação preservando configurações e banco SQLite, e retorno seguro à versão anterior (rollback) (`D21`).
- [ ] **N9.3** Implementar assistente inicial de primeira execução (`first-run`): inserção do token via interface (DPAPI), vínculo seguro do `UserId` (`D10`), teste de conexão, instalação/verificação do serviço Windows e detecção dos aplicativos autorizados instalados (`D21`).
- [ ] **N9.4** Construir instalador Windows `.exe` independente (incluindo registro do serviço automático com recuperação `D13` e atalho da bandeja no login) e desinstalador com opção explícita de preservar dados/histórico local (`D13`, `D21`, `D23`).
- [ ] **N9.5** Executar suíte completa de testes de privacidade e regressão em ambiente simulado: verificar que diagnósticos exportáveis, backups e logs não contêm token/DPAPI exposto, que não há telemetria de terceiros, que `D17` (sem WoL/`/ligar`) e `D20` (60s) seguem íntegros (`D10`, `D17`, `D20`, `D21`).
- [ ] **N9.6** Executar QA completo em build `Release` (suíte xUnit completa + validação assistida em hardware alvo Galaxy Book6 Pro para cenários que dependem do Windows real: serviço antes do login, bandeja, tela sem bloquear, tampa e sensores), registrando evidências objetivas para fechamento da etapa (`D22`, `D25`, `D26`).

## Decisões do coordenador para a N9 (13/12/2026)

1. **Instalador próprio em .NET** (`NotebookBot.Instalador`, publicado como `.exe` independente de arquivo único). A máquina não tem Inno Setup, WiX nem NSIS, e um instalador próprio permite testar a lógica com fakes. O pacote do serviço e da bandeja vai embutido no `.exe` como recurso (`pacote.zip` com SHA-256 conferido antes de extrair).
2. **Locais:** programa em `%ProgramFiles%\Notebook Bot\<versão>\` com junção `atual`; dados em `%ProgramData%\NotebookBot` (já usado); logs em `%ProgramData%\NotebookBot\logs`. Serviço `NotebookBot` automático, conta LocalSystem, recuperação reiniciar após 1 min nas três primeiras falhas (`D13`); bandeja na chave `Run` da máquina para todos os usuários.
3. **Toda mudança no sistema por interfaces** (`IGerenciadorServicosWindows`, `IRegistroInicializacao`, `ISistemaArquivosInstalacao`) com implementação real e falsa. Os testes nunca instalam serviço, nunca escrevem no registro real nem em `Program Files`: usam pasta temporária e fakes. Instalação real é validação física.
4. **Atualização:** canal por manifesto JSON (versão, data, notas em pt-BR, URL do pacote, SHA-256), URL configurável e **desligado por padrão** enquanto não houver canal público (o repositório é privado e o bot não guarda credencial do GitHub). Também "atualizar a partir de arquivo" escolhido pelo dono. Aplicação: confirmação explícita → para o serviço → nova versão ao lado da anterior → troca a junção `atual` → inicia → verificação de saúde por IPC em até 60 s; falhou, volta sozinho à versão anterior. Mantém as duas últimas versões; "voltar à versão anterior" manual na janela. Dados em `ProgramData` nunca são tocados.
5. **Logs em arquivo:** provedor próprio, um arquivo por dia, toda mensagem passa pelo `SanitizadorLogSeguro`; limpeza automática acima de 14 dias ou 50 MB.
6. **Diagnóstico exportável:** `.zip` com versão, estado do serviço, verificações por integração (Telegram, sensores, sessão/IPC, OpenUsage, histórico), consumo do próprio bot, últimos logs sanitizados e configuração sem segredos. Varredura obrigatória antes de gravar: qualquer padrão de token do Telegram, blob DPAPI ou chave conhecida aborta a exportação. Nada sai da máquina sozinho.
7. **Backup e restauração:** `.zip` das configurações (sem token; o token protegido por DPAPI é da máquina e não é portável), com opção de incluir o histórico. Restauração valida versão e esquema e faz cópia do estado atual antes de sobrescrever.
8. **Assistente inicial** (pranchas 02–04): token pela interface (protegido com DPAPI no serviço via IPC, nunca em arquivo da bandeja), vínculo pelo fluxo existente, teste de conexão e detecção dos aplicativos autorizados instalados. O token exposto anteriormente nunca é reutilizado.
9. **Desinstalação:** remove serviço, chave `Run` e programa; pergunta se preserva dados e histórico (padrão: preservar).

## Aceite (CP9)
- Instalador `.exe` gera instalação limpa em diretório/ambiente de validação, registra serviço e bandeja, conclui assistente inicial e desinstala preservando ou removendo dados conforme escolha (`D21`).
- Verificação automatizada de pacote de diagnóstico exportado e logs confirma `0` vazamentos de token ou dados sensíveis (`D21`).
- 100% da suíte `dotnet test -c Release` passa após a última edição, com relatório de auditoria final cobrindo `D1–D26` (respeitando `D2`/`D15` invalidadas por `D17`).
- Checklist visual confirma aderência às 40 telas aprovadas em `D26` e marca apenas o que foi verificado com evidência real.
