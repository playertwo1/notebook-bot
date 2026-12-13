# Notebook Bot

Aplicativo Windows e bot privado no Telegram em português brasileiro para acompanhar e controlar um notebook pessoal à distância (Samsung Galaxy Book6 Pro como referência de alvo), mantendo aplicativos e agentes em execução com a tela apagada.

> **Estado atual (13/12/2026):** **apenas documentação e referências visuais**. A fase **[N0 — Fundação](docs/roadmap/windows/N0-FUNDACAO.md)** está **em andamento sem aceite (CP0 pendente)**; as fases **N1–N9** estão **não iniciadas**. Ainda não há solução `.NET`, código-fonte em `src/`, testes executados ou instalador gerado.

## Fora de escopo (D17)

- **Ativação remota (`/ligar` e Wake-on-LAN):** explicitamente removida do escopo por **D17**, invalidando **D2** e **D15** e revisando **D1** e **D14**. Permanecem no escopo avisos de inicialização/retorno, reinício, suspensão, hibernação, controle de tela, tampa, perfis, aplicativos, agentes, automações, histórico e manutenção.

## Documentação do projeto

| Documento | Finalidade | Estado |
|---|---|---|
| [ROADMAP.md](ROADMAP.md) | Índice raiz de etapas do projeto | Ativo (N0 em andamento sem aceite) |
| [docs/roadmap/WINDOWS.md](docs/roadmap/WINDOWS.md) | Índice curto da etapa Windows (`N0`–`N9`) | Ativo |
| [docs/ARQUITETURA.md](docs/ARQUITETURA.md) | Arquitetura-alvo, componentes, contratos, segurança e mapa `D1–D26` | Rascunho de referência |
| [docs/questionario/2026-12-13-notebook-bot.md](docs/questionario/2026-12-13-notebook-bot.md) | Decisões fechadas (`D1–D26`) e itens em aberto | Fonte de verdade de escopo |
| [docs/referencias/telas/index.html](docs/referencias/telas/index.html) | Galeria visual aprovada em 13/12/2026 (40 telas, valores ilustrativos) | Aprovação visual (**D26**); código pendente |

## Roadmap por fases (N0–N9)

| Fase | Escopo resumido | Checkpoint | Estado | Documento |
|---|---|---|---|---|
| **N0** | Fundação `.NET 10` Windows C# (`Core`, `Worker`, `WPF` bandeja, `xUnit`, build `Release` e regra `D20`) | CP0 | Em andamento | [N0-FUNDACAO.md](docs/roadmap/windows/N0-FUNDACAO.md) |
| **N1** | Serviço Windows automático e bandeja com IPC local seguro | CP1 | Não iniciada | [N1-SERVICO-BANDEJA-IPC.md](docs/roadmap/windows/N1-SERVICO-BANDEJA-IPC.md) |
| **N2** | Vínculo local seguro, proteção DPAPI e canal Telegram privado | CP2 | Não iniciada | [N2-VINCULO-TELEGRAM.md](docs/roadmap/windows/N2-VINCULO-TELEGRAM.md) |
| **N3** | Sensores locais, bateria, rede e telemetria | CP3 | Não iniciada | [N3-SENSORES.md](docs/roadmap/windows/N3-SENSORES.md) |
| **N4** | Tela, tampa, modos (`/autonomo`, `/transporte`) e perfis de energia | CP4 | Não iniciada | [N4-ENERGIA-TAMPA-PERFIS.md](docs/roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md) |
| **N5** | Gerenciamento de aplicativos autorizados e agentes | CP5 | Não iniciada | [N5-APPS-AGENTES.md](docs/roadmap/windows/N5-APPS-AGENTES.md) |
| **N6** | Automações (`/inteligente`) e agendamentos protegidos (`D11`, `D12`) | CP6 | Não iniciada | [N6-AUTOMACOES.md](docs/roadmap/windows/N6-AUTOMACOES.md) |
| **N7** | Histórico SQLite (`D9`), alertas (`D4`) e relatórios (`D8`) | CP7 | Não iniciada | [N7-HISTORICO-ALERTAS-RELATORIOS.md](docs/roadmap/windows/N7-HISTORICO-ALERTAS-RELATORIOS.md) |
| **N8** | Interface completa Windows (bandeja + dashboard) e Telegram (`D18`, `D19`, `D24`, `D26`) | CP8 | Não iniciada | [N8-UI-WINDOWS-TELEGRAM.md](docs/roadmap/windows/N8-UI-WINDOWS-TELEGRAM.md) |
| **N9** | Instalador `.exe`, manutenção, atualização/rollback, privacidade e QA (`D21`) | CP9 | Não iniciada | [N9-INSTALADOR-MANUTENCAO-QA.md](docs/roadmap/windows/N9-INSTALADOR-MANUTENCAO-QA.md) |

## Diretrizes de governança e validação

- **Governança de execução (`D22`, `D25`):** implementação e testes são delegados a subagentes conforme cota, reservando Codex exclusivamente à coordenação, decisões e auditoria.
- **Testes sem impacto real:** toda suíte automatizada (`N0`–`N9`) deve rodar com dados sintéticos, canais/relógios simulados e abstrações de energia/sistema, sem usar tokens reais, IDs reais ou desligar/suspender/hibernar o host durante os testes.
- **Pendências abertas:** decisões listadas em `## Em aberto` do questionário e validações de hardware do Galaxy Book6 Pro (sensores térmicos/watts, Samsung Settings, posição da tampa e hibernação desativada segundo `powercfg /a`) permanecem abertas e mapeadas nas respectivas fases.
