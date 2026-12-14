# Notebook Bot

Aplicativo Windows e bot privado no Telegram em português brasileiro para acompanhar e controlar um notebook pessoal à distância (Samsung Galaxy Book6 Pro como referência de alvo), mantendo aplicativos e agentes em execução com a tela apagada.

> **Estado atual (13/12/2026):** as fases **[N0 — Fundação](docs/roadmap/windows/N0-FUNDACAO.md)** (CP0, `10/10`), **[N1 — Serviço, Bandeja e IPC](docs/roadmap/windows/N1-SERVICO-BANDEJA-IPC.md)** (CP1, `45/45`), **[N2 — Vínculo e Telegram](docs/roadmap/windows/N2-VINCULO-TELEGRAM.md)** (CP2, `67/67`), **[N3 — Sensores](docs/roadmap/windows/N3-SENSORES.md)** (CP3, `89/89`) e **[N4 — Energia, Tampa e Perfis](docs/roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md)** (CP4 aprovado no escopo automatizado, `119/119` em `TestResults/CP4-recuperacao.trx`, validação física pendente) foram concluídas no escopo automatizado; a fase **[N5 — Aplicativos e Agentes](docs/roadmap/windows/N5-APPS-AGENTES.md)** foi **concluída no escopo automatizado em 13/12/2026 (CP5 aprovado após auditoria, `178/178` em `TestResults/CP5-correcoes.trx`)**, mantendo pendentes os testes com Telegram real, instalação SCM, abertura real da UI WPF/apps e validações físicas no hardware; a fase **[N6 — Automações](docs/roadmap/windows/N6-AUTOMACOES.md)** foi **concluída no escopo automatizado (CP6 aprovado após auditoria, `254/254` em `TestResults/CP6-correcoes.trx`)**; a fase **[N7 — Histórico, Alertas e Relatórios](docs/roadmap/windows/N7-HISTORICO-ALERTAS-RELATORIOS.md)** foi **concluída no escopo automatizado (CP7 aprovado após auditoria, `426/426` em `TestResults/CP7-final-1.trx`)**; a fase **[N8 — Interface Windows e Telegram](docs/roadmap/windows/N8-UI-WINDOWS-TELEGRAM.md)** foi **concluída no escopo automatizado em 14/12/2026 (CP8 aprovado após auditoria, `511/511` em `TestResults/CP8-final-1.trx`)**; a fase **N9** está **em andamento**.

## Fora de escopo (D17)

- **Ativação remota (`/ligar` e Wake-on-LAN):** explicitamente removida do escopo por **D17**, invalidando **D2** e **D15** e revisando **D1** e **D14**. Permanecem no escopo avisos de inicialização/retorno, reinício, suspensão, hibernação, controle de tela, tampa, perfis, aplicativos, agentes, automações, histórico e manutenção.

## Documentação do projeto

| Documento | Finalidade | Estado |
|---|---|---|
| [ROADMAP.md](ROADMAP.md) | Índice raiz de etapas do projeto | Ativo (N0–N8 concluídas no escopo automatizado) |
| [docs/roadmap/WINDOWS.md](docs/roadmap/WINDOWS.md) | Índice curto da etapa Windows (`N0`–`N9`) | Ativo |
| [docs/ARQUITETURA.md](docs/ARQUITETURA.md) | Arquitetura-alvo, componentes, contratos, segurança e mapa `D1–D26` | Ativo (N0–N8 concluídas no escopo automatizado) |
| [docs/questionario/2026-12-13-notebook-bot.md](docs/questionario/2026-12-13-notebook-bot.md) | Decisões fechadas (`D1–D26`) e itens em aberto | Fonte de verdade de escopo |
| [docs/referencias/telas/index.html](docs/referencias/telas/index.html) | Galeria visual aprovada em 13/12/2026 (40 telas, valores ilustrativos) | Aprovação visual (**D26**); código pendente |

## Roadmap por fases (N0–N9)

| Fase | Escopo resumido | Checkpoint | Estado | Documento |
|---|---|---|---|---|
| **N0** | Fundação `.NET 10` Windows C# (`Core`, `Worker`, `WPF` bandeja, `xUnit`, build `Release` e regra `D20`) | CP0 | Concluída (13/12/2026) | [N0-FUNDACAO.md](docs/roadmap/windows/N0-FUNDACAO.md) |
| **N1** | Serviço Windows automático e bandeja com IPC local seguro | CP1 | Concluída no escopo automatizado (13/12/2026; 45/45 TRX; sem instalação ou UI real) | [N1-SERVICO-BANDEJA-IPC.md](docs/roadmap/windows/N1-SERVICO-BANDEJA-IPC.md) |
| **N2** | Vínculo local seguro, proteção DPAPI e canal Telegram privado | CP2 | Concluída no escopo automatizado (13/12/2026; 67/67 TRX; sem Telegram real, SCM ou WPF real) | [N2-VINCULO-TELEGRAM.md](docs/roadmap/windows/N2-VINCULO-TELEGRAM.md) |
| **N3** | Sensores locais, bateria, rede e telemetria | CP3 | Concluída no escopo automatizado (13/12/2026; 89/89 TRX, +18 regressões; validações físicas pendentes) | [N3-SENSORES.md](docs/roadmap/windows/N3-SENSORES.md) |
| **N4** | Tela, tampa, modos (`/autonomo`, `/transporte`) e perfis de energia | CP4 | Concluída no escopo automatizado (13/12/2026; 119/119 TRX; validação física pendente) | [N4-ENERGIA-TAMPA-PERFIS.md](docs/roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md) |
| **N5** | Gerenciamento de aplicativos autorizados e agentes | CP5 | Concluída no escopo automatizado (13/12/2026; 178/178 TRX; validação física pendente) | [N5-APPS-AGENTES.md](docs/roadmap/windows/N5-APPS-AGENTES.md) |
| **N6** | Automações (`/inteligente`) e agendamentos protegidos (`D11`, `D12`) | CP6 | Concluída no escopo automatizado (13/12/2026; 254/254 TRX; validação física pendente) | [N6-AUTOMACOES.md](docs/roadmap/windows/N6-AUTOMACOES.md) |
| **N7** | Histórico SQLite (`D9`), alertas (`D4`) e relatórios (`D8`) | CP7 | Concluída no escopo automatizado (13/12/2026; 426/426 TRX; validação física pendente) | [N7-HISTORICO-ALERTAS-RELATORIOS.md](docs/roadmap/windows/N7-HISTORICO-ALERTAS-RELATORIOS.md) |
| **N8** | Interface completa Windows (bandeja + dashboard) e Telegram (`D18`, `D19`, `D24`, `D26`) | CP8 | Concluída no escopo automatizado (14/12/2026; 511/511 TRX; validação física pendente) | [N8-UI-WINDOWS-TELEGRAM.md](docs/roadmap/windows/N8-UI-WINDOWS-TELEGRAM.md) |
| **N9** | Instalador `.exe`, manutenção, atualização/rollback, privacidade e QA (`D21`) | CP9 | Em andamento | [N9-INSTALADOR-MANUTENCAO-QA.md](docs/roadmap/windows/N9-INSTALADOR-MANUTENCAO-QA.md) |

## Diretrizes de governança e validação

- **Governança de execução (`D22`, `D25`):** implementação e testes são delegados a subagentes conforme cota, reservando Codex exclusivamente à coordenação, decisões e auditoria.
- **Testes sem impacto real:** toda suíte automatizada (`N0`–`N9`) deve rodar com dados sintéticos, canais/relógios simulados e abstrações de energia/sistema, sem usar tokens reais, IDs reais ou desligar/suspender/hibernar o host durante os testes.
- **Pendências abertas:** decisões listadas em `## Em aberto` do questionário e validações de hardware do Galaxy Book6 Pro (sensores térmicos/watts, Samsung Settings, posição da tampa e hibernação desativada segundo `powercfg /a`) permanecem abertas e mapeadas nas respectivas fases.
