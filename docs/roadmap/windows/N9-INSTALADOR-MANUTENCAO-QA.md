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

## Aceite (CP9)
- Instalador `.exe` gera instalação limpa em diretório/ambiente de validação, registra serviço e bandeja, conclui assistente inicial e desinstala preservando ou removendo dados conforme escolha (`D21`).
- Verificação automatizada de pacote de diagnóstico exportado e logs confirma `0` vazamentos de token ou dados sensíveis (`D21`).
- 100% da suíte `dotnet test -c Release` passa após a última edição, com relatório de auditoria final cobrindo `D1–D26` (respeitando `D2`/`D15` invalidadas por `D17`).
- Checklist visual confirma aderência às 40 telas aprovadas em `D26` e marca apenas o que foi verificado com evidência real.
