# N4 — Energia, Tela, Tampa e Perfis

**Estado:** Não iniciada. **Checkpoint:** CP4. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Controle local/remoto de tela sem bloquear sessão, brilho, bloqueio explícito, ações da tampa em tomada e bateria, modos `/autonomo` e `/transporte`, os 7 perfis configuráveis + editor `/perfis` e ações básicas de energia (`suspender`, `hibernar`, `reiniciar`, `desligar` com contagem cancelável), respeitando `D17` (`D1`, `D6`, `D7`, `D11`).

**Pré-requisito:** CP3 aprovado (`N3` concluída).

## Subfases
- [ ] **N4.1** **Decidir padrões abertos de tampa e perfis:** definir comportamento padrão inicial da tampa (tomada vs. bateria), política quando hibernação estiver desativada no Windows (`powercfg /a`) e precedência entre seleção manual de perfil e automações (`D6`, `D7`, `Em aberto`).
- [ ] **N4.2** **Validar suporte real de tela/tampa/hibernação:** verificar no alvo o método seguro para apagar a tela sem bloquear a sessão via `Tray` (sem acionar lock screen), ajuste de brilho (0–100%), consulta de estado da tampa/display e detecção de disponibilidade de hibernação (`D1`, `D6`, `D11`).
- [ ] **N4.3** Implementar no `Tray`/`Service` (via `IControleTela` e IPC) apagar tela sem bloquear, reacender remotamente, bloquear voluntariamente (`/bloquear`), ajustar brilho e tempo de desligamento do vídeo, e inibir suspensão automática durante tarefas (`D1`, `D6`).
- [ ] **N4.4** Implementar gerenciador de tampa e modos (`IControleEnergia`): alternar ação da tampa (continuar funcionando, suspender ou hibernar) separadamente para tomada e bateria, executar `/autonomo` (com duração opcional ex.: `/autonomo 4h`, tela apagada, alerta ao desconectar carregador, hibernação/proteção em nível crítico e restauração ao sair) e `/transporte` (restaurar suspensão/hibernação e avisar ao fechar tampa na bateria em modo autônomo) (`D6`).
- [ ] **N4.5** Implementar os perfis `/economico`, `/equilibrado`, `/desempenho`, `/modoia`, `/noturno`, `/servidor` e o CRUD de perfis personalizados (`/perfis` com brilho, plano de energia, apps, suspensão, tampa e notificações) (`D7`).
- [ ] **N4.6** Implementar comandos de energia com contagem regressiva cancelável de 30s (`desligar`, `reiniciar`), `suspender` e `hibernar` com verificação de disponibilidade e resumo pré-desligamento (`D11`, `D17`).
- [ ] **N4.7** Criar testes xUnit com simuladores de `IControleTela` e `IControleEnergia` (incluindo máquina de estados de `/autonomo` + `/transporte`, restauração de configurações anteriores, cancelamento dentro dos 30s e ausência total de `/ligar` ou Wake-on-LAN) sem jamais desligar/suspender o host de teste (`D2`, `D6`, `D7`, `D11`, `D15`, `D17`).

## Aceite (CP4)
- Testes xUnit validam 100% das transições de tela, tampa, `/autonomo [duração]`, `/transporte`, 7 perfis base + `/perfis`, cancelamento de desligamento em 30s e bloqueio de hibernação quando indisponível no SO simulado.
- Documentação da fase registra claramente que apagar a tela sem bloquear não substitui bloqueio de sessão contra acesso físico (`D6`).
- Zero ações reais de energia são disparadas durante testes automatizados; zero suporte a `/ligar` ou Wake-on-LAN (`D17`).
