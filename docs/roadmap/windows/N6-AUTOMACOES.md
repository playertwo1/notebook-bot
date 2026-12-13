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

## Decisões N6.1 (coordenador, 13/12/2026)

Registradas antes de qualquer código em `src/`. Valores são padrões configuráveis, não constantes fixas.

1. **Política padrão ao criar agendamento:** `SolicitarAutorizacao`. Quando o horário chega com trabalho ativo ou desconhecido, o bot pergunta pelo Telegram com botões `Executar agora` / `Aguardar conclusão` / `Cancelar`. Sem resposta em **15 min**, a ação é **cancelada** e o dono é avisado. O bot nunca executa ação de energia sem autorização explícita quando há trabalho ativo ou desconhecido.
2. **`AguardarPrazoEHibernar`:** prazo padrão **60 min** (mín. 5 min, máx. 24 h). A criação é recusada se a hibernação estiver indisponível no momento. Se, no fim do prazo, a hibernação estiver indisponível, a ação é cancelada com aviso: nunca troca hibernação por desligamento.
3. **`AguardarConclusao`:** reavalia a cada ciclo; executa quando o detector confirmar ausência de trabalho ativo por **2 ciclos consecutivos** (janela de estabilidade). Limite de espera de **24 h**, depois cancela com aviso. Estado desconhecido **não** conta como concluído.
4. **`Cancelar`:** com trabalho ativo ou desconhecido no horário, cancela e avisa.
5. **Sem trabalho ativo e estado conhecido:** desligar e reiniciar passam pela contagem de **30 s** cancelável existente (`GerenciadorAcoesEnergia`); hibernar e suspender executam direto com aviso.
6. **Estado desconhecido = ativo** para fins de proteção (`D11` ressalva). A mensagem diz explicitamente "não foi possível confirmar o término".
7. **"Quando todos os agentes terminarem":** dispara quando nenhum processo dos 6 agentes de `D1` estiver em execução (evidência positiva pela listagem da sessão via IPC) por 2 ciclos consecutivos. Bandeja/IPC indisponível = desconhecido = não dispara, avisa uma vez.
8. **Execução atrasada:** agendamento cujo horário passou enquanto o serviço estava parado ou o notebook suspenso é executado só se o atraso for ≤ **5 min**. Acima disso fica `AtrasadoAguardandoDecisao` e o dono recebe botões `Executar agora` / `Cancelar`; nunca executa em bloco ao voltar.
9. **Sem repetição após reinício:** o estado vai para `Disparando` e é gravado (escrita atômica) **antes** de chamar a ação. Ao subir, um agendamento em `Disparando` não é reexecutado: reiniciar vira `Concluido` com aviso "Windows voltou após reinício agendado" (`D11` 15); as demais ações viram `Interrompido` com aviso.
10. **`D20`:** criar ou cancelar agendamento é comando de controle sujeito aos 60 s e à confirmação; um agendamento já confirmado e persistido nunca é descartado por expiração de comandos posteriores.
11. **Precedência de perfis:** mantida a regra da N4 — seleção manual prevalece até `/inteligente` ser reativado.
12. **Gatilhos iniciais do `/inteligente`** (avaliados em ordem, primeiro que casar; permanência mínima de **10 min** por perfil para evitar alternância):
    - na bateria e bateria ≤ 20% → `/economico`;
    - agentes ativos e tampa fechada → `/modoia`;
    - na tomada e CPU ≥ 70% por 5 min → `/desempenho`;
    - entre 23:00 e 07:00 e ocioso ≥ 15 min → `/noturno`;
    - nenhum → `/equilibrado`.
    Sensor indisponível faz a regra que depende dele não casar.
13. **Detecção de trabalho (`N6.2`):** compilações por nome de processo numa lista fechada e configurável (`MSBuild`, `VBCSCompiler`, `csc`, `cl`, `link`, `cargo`, `rustc`, `gradle`; outras ferramentas não são detectadas e a mensagem diz isso); downloads por arquivos `*.crdownload`, `*.part`, `*.partial`, `*.download` alterados nos últimos 2 min na pasta Downloads do dono; arquivos não salvos **não são detectáveis de forma confiável** e são reportados como "não verificável", nunca como "nenhum".

## Aceite (CP6)
- `100%` dos testes xUnit de agendamento e `/inteligente` passam com relógio falso avançando cenários determinísticos (mínimo 1 caso por política de `D12` + caso de estado desconhecido + caso de preservação `D20`).
- Decisões pendentes de `N6.1` ficam registradas no código e na documentação de configuração padrão antes de qualquer entrega em `src/`.
- Nenhuma transição real de desligamento, reinício, suspensão ou hibernação ocorre na execução da suíte.
