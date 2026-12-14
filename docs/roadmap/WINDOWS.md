# Etapa: Windows (Notebook Bot)

**Estado:** N0 concluída em 13/12/2026 (CP0 aprovado); N1 concluída no escopo automatizado (CP1 aceito, 45/45 TRX); N2 concluída no escopo automatizado (CP2 aceito, 67/67 TRX); N3 concluída no escopo automatizado (CP3 aceito, 89/89 TRX); N4 concluída no escopo automatizado (CP4 aprovado, 119/119 TRX em `TestResults/CP4-recuperacao.trx`, validação física pendente); N5 concluída no escopo automatizado (CP5 aprovado, 178/178 TRX em `TestResults/CP5-correcoes.trx`, validação física pendente); N6 concluída no escopo automatizado (CP6 aprovado, 254/254 TRX em `TestResults/CP6-correcoes.trx`, validação física pendente); N7 concluída no escopo automatizado (CP7 aprovado, 426/426 TRX em `TestResults/CP7-final-1.trx`, validação física pendente); N8 concluída no escopo automatizado (CP8 aprovado, 511/511 TRX em `TestResults/CP8-final-1.trx`, validação física pendente); N9 em andamento. Atualizado em 14/12/2026.

**Objetivo:** Entregar o aplicativo Windows completo (serviço + bandeja WPF) e bot privado no Telegram em pt-BR para o **Notebook Bot**, excluindo definitivamente despertar remoto/Wake-on-LAN (`D17`) e abandonando qualquer integração que dependa de hardware/servidor auxiliar (`D14`, `D16`).

**Decisões:** [Questionário 2026-12-13](../questionario/2026-12-13-notebook-bot.md) · **Arquitetura:** [ARQUITETURA.md](../ARQUITETURA.md). **Princípio:** Serviço antes do login + bandeja na sessão, segurança local estrita e simulações sem dados ou ações reais de energia.

Este arquivo é só um índice. Para trabalhar numa fase, leia apenas o documento dela.

| Fase | Resultado | Checkpoint | Estado | Documento |
|---|---|---|---|---|
| N0 | Solução `.NET 10` Windows (`Core`, `Worker`, `WPF`, `xUnit`), build `Release`, isolamento e regra `D20` testada | CP0 | Concluída (13/12/2026) | [N0 — Fundação](windows/N0-FUNDACAO.md) |
| N1 | Serviço Windows automático com recuperação e IPC local seguro autenticado com a bandeja WPF | CP1 | Concluída no escopo automatizado (13/12/2026; 45/45 TRX) | [N1 — Serviço, Bandeja e IPC](windows/N1-SERVICO-BANDEJA-IPC.md) |
| N2 | Vínculo local seguro (`D10`), token protegido por DPAPI e pipeline Telegram com expiração (`D20`) | CP2 | Concluída no escopo automatizado (13/12/2026; 67/67 TRX; sem Telegram real, SCM ou WPF real) | [N2 — Vínculo e Telegram](windows/N2-VINCULO-TELEGRAM.md) |
| N3 | Coleta isolada de CPU, GPU, RAM, SSD, bateria, rede e sensores Samsung com falhas degradadas | CP3 | Concluída no escopo automatizado (13/12/2026; 89/89 TRX, +18 regressões; validações físicas pendentes) | [N3 — Sensores](windows/N3-SENSORES.md) |
| N4 | Controle de tela sem bloqueio, tampa, modos (`/autonomo`, `/transporte`) e 8 perfis (`D6`, `D7`) | CP4 | Concluída no escopo automatizado (13/12/2026; 119/119 TRX; validação física pendente) | [N4 — Energia, Tampa e Perfis](windows/N4-ENERGIA-TAMPA-PERFIS.md) |
| N5 | Gestão de apps autorizados, grupos, recuperação e acompanhamento de agentes/OpenUsage (`D5`) | CP5 | Concluída no escopo automatizado (13/12/2026; 178/178 TRX; validação física pendente) | [N5 — Apps e Agentes](windows/N5-APPS-AGENTES.md) |
| N6 | Modo `/inteligente` e agendamentos protegidos com políticas configuráveis (`D7`, `D11`, `D12`) | CP6 | Concluída no escopo automatizado (13/12/2026; 254/254 TRX; validação física pendente) | [N6 — Automações](windows/N6-AUTOMACOES.md) |
| N7 | Histórico SQLite com retenção 90d/permanente (`D9`), 26 avisos (`D4`), gráficos e PDF/CSV (`D8`) | CP7 | Concluída no escopo automatizado (13/12/2026; 426/426 TRX; validação física pendente) | [N7 — Histórico, Alertas e Relatórios](windows/N7-HISTORICO-ALERTAS-RELATORIOS.md) |
| N8 | Painel compacto/dashboard Windows (`D19`, `D24`, `D26`) e painéis/menus Telegram (`D3`, `D18`) | CP8 | Concluída no escopo automatizado (14/12/2026; 511/511 TRX; validação física pendente) | [N8 — UI Windows e Telegram](windows/N8-UI-WINDOWS-TELEGRAM.md) |
| N9 | Instalador `.exe`, assistente, atualização/rollback, diagnóstico, backup e QA final (`D21`) | CP9 | Não iniciada | [N9 — Instalador, Manutenção e QA](windows/N9-INSTALADOR-MANUTENCAO-QA.md) |

## Regras da etapa
- Avance apenas em ordem (`CP0` → `CP9`); nenhuma subfase pode ser marcada `[x]` sem evidência real executada após a última edição.
- Respeite `D17` (`D2` e `D15` invalidadas): nunca implementar `/ligar`, Wake-on-LAN ou infraestrutura externa (`D14`, `D16`).
- Todos os testes automatizados devem usar dados sintéticos, relógios falsos e provedores simulados, sem segredos reais nem transições reais de energia no host.
- Siga `D22` e `D25`: subagentes executam implementação e testes conforme cota; Codex permanece restrito à coordenação, decisões e auditoria.
