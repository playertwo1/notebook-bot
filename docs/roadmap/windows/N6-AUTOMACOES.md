# N6 — Automações e Agendamentos Protegidos

**Estado:** Não iniciada. **Checkpoint:** CP6. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Motor de automação inteligente de perfis (`/inteligente`) e agendamentos de energia/aplicativos com proteção configurável por agendamento, detecção de tarefas/compilações/downloads/arquivos não salvos e preservação de agendamentos confirmados mesmo após expiração de novos comandos (`D7`, `D11`, `D12`, `D20`).

**Pré-requisito:** CP5 aprovado (`N5` concluída).

## Subfases
- [ ] **N6.1** **Decidir políticas padrão de automação e agendamento:** definir a política padrão sugerida ao criar um agendamento (`aguardar conclusão`, `aguardar prazo e hibernar`, `solicitar autorização` ou `cancelar`), a precedência entre seleção manual de perfil e `/inteligente`, e o conjunto inicial de gatilhos padrão (`D7`, `D12`, `Em aberto`).
- [ ] **N6.2** Implementar detector de trabalho em andamento (`IDetectorAtividade`): verificar agentes ativos (`N5`), compilações e downloads detectáveis, estado de arquivos potencialmente não salvos e marcar explicitamente quando o término não puder ser confirmado (`D11`, `D12`).
- [ ] **N6.3** Implementar motor de agendamentos protegidos por item (`D11`, `D12`): agendar desligar, reiniciar, hibernar, suspender ou ações de apps por horário fixo, intervalo ou conclusão de todos os agentes, permitindo consultar e cancelar agendamentos e confirmar retorno pós-reinício (`D11`).
- [ ] **N6.4** Implementar as 4 políticas individuais por agendamento quando o horário chegar com trabalho ativo: aguardar conclusão, aguardar prazo configurável e hibernar (validando disponibilidade da hibernação), pedir autorização pelo Telegram ou cancelar (`D12`).
- [ ] **N6.5** Implementar o avaliador de regras do perfil `/inteligente` (gatilhos por horário, energia tomada/bateria, nível de bateria, carga de CPU, agentes ativos, estado da tampa e ociosidade), respeitando a precedência definida em `N6.1` (`D7`).
- [ ] **N6.6** Garantir persistência transacional dos agendamentos confirmados para que sobrevivam à regra `D20` (comandos vencidos descartados sem cancelar agendamentos confirmados) e a reinícios do serviço (`D11`, `D20`).
- [ ] **N6.7** Criar testes xUnit com relógio simulado cobrindo cada uma das 4 políticas de `D12`, estado desconhecido de tarefa, precedência manual vs `/inteligente`, disparo "quando todos os agentes terminarem" e preservação de agendamentos sob expiração `D20`, sem ações reais de energia (`D7`, `D11`, `D12`, `D20`).

## Aceite (CP6)
- `100%` dos testes xUnit de agendamento e `/inteligente` passam com relógio falso avançando cenários determinísticos (mínimo 1 caso por política de `D12` + caso de estado desconhecido + caso de preservação `D20`).
- Decisões pendentes de `N6.1` ficam registradas no código e na documentação de configuração padrão antes de qualquer entrega em `src/`.
- Nenhuma transição real de desligamento, reinício, suspensão ou hibernação ocorre na execução da suíte.
