# Notebook Bot

Aplicativo Windows e bot privado no Telegram em português brasileiro para acompanhar e controlar um notebook pessoal à distância (Samsung Galaxy Book6 Pro como referência de alvo), mantendo aplicativos e agentes em execução com a tela apagada.

> **Estado atual (13/12/2026):** a fase **[N0 — Fundação](docs/roadmap/windows/N0-FUNDACAO.md)** foi **concluída em 13/12/2026 (CP0 aprovado)** (`10/10` testes em `TestResults/CP0.trx`), a fase **[N1 — Serviço, Bandeja e IPC](docs/roadmap/windows/N1-SERVICO-BANDEJA-IPC.md)** foi **concluída no escopo automatizado em 13/12/2026 (CP1 aceito; `45/45` testes em `TestResults/CP1-revisao.trx`)**, a fase **[N2 — Vínculo e Telegram](docs/roadmap/windows/N2-VINCULO-TELEGRAM.md)** foi **concluída no escopo automatizado em 13/12/2026 (CP2 aceito; `67/67` testes em `TestResults/CP2-retomada.trx`)** e a fase **[N3 — Sensores](docs/roadmap/windows/N3-SENSORES.md)** foi **concluída no escopo automatizado em 13/12/2026 (CP3 aceito; `89/89` testes em `TestResults/CP3-revisao.trx`, incluindo 18 regressões)**, mantendo pendentes os testes com Telegram real, instalação SCM, abertura real da UI WPF e validações físicas no hardware. A fase **[N4 — Energia, Tampa e Perfis](docs/roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md)** está **em andamento (CP4 pendente)**; as fases **N5–N9** seguem **não iniciadas**.

## Fora de escopo (D17)

- **Ativação remota (`/ligar` e Wake-on-LAN):** explicitamente removida do escopo por **D17**, invalidando **D2** e **D15** e revisando **D1** e **D14**. Permanecem no escopo avisos de inicialização/retorno, reinício, suspensão, hibernação, controle de tela, tampa, perfis, aplicativos, agentes, automações, histórico e manutenção.

## Documentação do projeto

| Documento | Finalidade | Estado |
|---|---|---|
| [ROADMAP.md](ROADMAP.md) | Índice raiz de etapas do projeto | Ativo (N0–N3 concluídas no escopo automatizado; N4 em andamento, CP4 pendente) |
| [docs/roadmap/WINDOWS.md](docs/roadmap/WINDOWS.md) | Índice curto da etapa Windows (`N0`–`N9`) | Ativo |
| [docs/ARQUITETURA.md](docs/ARQUITETURA.md) | Arquitetura-alvo, componentes, contratos, segurança e mapa `D1–D26` | Ativo (N0–N3 concluídas no escopo automatizado; N4 em andamento) |
| [docs/questionario/2026-12-13-notebook-bot.md](docs/questionario/2026-12-13-notebook-bot.md) | Decisões fechadas (`D1–D26`) e itens em aberto | Fonte de verdade de escopo |
| [docs/referencias/telas/index.html](docs/referencias/telas/index.html) | Galeria visual aprovada em 13/12/2026 (40 telas, valores ilustrativos) | Aprovação visual (**D26**); código pendente |

## Roadmap por fases (N0–N9)

| Fase | Escopo resumido | Checkpoint | Estado | Documento |
|---|---|---|---|---|
| **N0** | Fundação `.NET 10` Windows C# (`Core`, `Worker`, `WPF` bandeja, `xUnit`, build `Release` e regra `D20`) | CP0 | Concluída (13/12/2026) | [N0-FUNDACAO.md](docs/roadmap/windows/N0-FUNDACAO.md) |
| **N1** | Serviço Windows automático e bandeja com IPC local seguro | CP1 | Concluída no escopo automatizado (13/12/2026; 45/45 TRX; sem instalação ou UI real) | [N1-SERVICO-BANDEJA-IPC.md](docs/roadmap/windows/N1-SERVICO-BANDEJA-IPC.md) |
| **N2** | Vínculo local seguro, proteção DPAPI e canal Telegram privado | CP2 | Concluída no escopo automatizado (13/12/2026; 67/67 TRX; sem Telegram real, SCM ou WPF real) | [N2-VINCULO-TELEGRAM.md](docs/roadmap/windows/N2-VINCULO-TELEGRAM.md) |
| **N3** | Sensores locais, bateria, rede e telemetria | CP3 | Concluída no escopo automatizado (13/12/2026; 89/89 TRX, +18 regressões; validações físicas pendentes) | [N3-SENSORES.md](docs/roadmap/windows/N3-SENSORES.md) |
| **N4** | Tela, tampa, modos (`/autonomo`, `/transporte`) e perfis de energia | CP4 | Em andamento (CP4 pendente) | [N4-ENERGIA-TAMPA-PERFIS.md](docs/roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md) |
| **N5** | Gerenciamento de aplicativos autorizados e agentes | CP5 | Não iniciada | [N5-APPS-AGENTES.md](docs/roadmap/windows/N5-APPS-AGENTES.md) |
| **N6** | Automações (`/inteligente`) e agendamentos protegidos (`D11`, `D12`) | CP6 | Não iniciada | [N6-AUTOMACOES.md](docs/roadmap/windows/N6-AUTOMACOES.md) |
| **N7** | Histórico SQLite (`D9`), alertas (`D4`) e relatórios (`D8`) | CP7 | Não iniciada | [N7-HISTORICO-ALERTAS-RELATORIOS.md](docs/roadmap/windows/N7-HISTORICO-ALERTAS-RELATORIOS.md) |
| **N8** | Interface completa Windows (bandeja + dashboard) e Telegram (`D18`, `D19`, `D24`, `D26`) | CP8 | Não iniciada | [N8-UI-WINDOWS-TELEGRAM.md](docs/roadmap/windows/N8-UI-WINDOWS-TELEGRAM.md) |
| **N9** | Instalador `.exe`, manutenção, atualização/rollback, privacidade e QA (`D21`) | CP9 | Não iniciada | [N9-INSTALADOR-MANUTENCAO-QA.md](docs/roadmap/windows/N9-INSTALADOR-MANUTENCAO-QA.md) |

## Diretrizes de governança e validação

- **Governança de execução (`D22`, `D25`):** implementação e testes são delegados a subagentes conforme cota, reservando Codex exclusivamente à coordenação, decisões e auditoria.
- **Testes sem impacto real:** toda suíte automatizada (`N0`–`N9`) deve rodar com dados sintéticos, canais/relógios simulados e abstrações de energia/sistema, sem usar tokens reais, IDs reais ou desligar/suspender/hibernar o host durante os testes.
- **Pendências abertas:** decisões listadas em `## Em aberto` do questionário e validações de hardware do Galaxy Book6 Pro (sensores térmicos/watts, Samsung Settings, posição da tampa e hibernação desativada segundo `powercfg /a`) permanecem abertas e mapeadas nas respectivas fases.
