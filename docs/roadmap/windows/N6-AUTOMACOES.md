# N6 — Automações e Agendamentos Protegidos

**Estado:** Concluída no escopo automatizado em 13/12/2026 — **CP6 aprovado pelo coordenador** após duas rodadas de auditoria, `254/254` em `TestResults/CP6-correcoes.trx` e 3 execuções seguidas sem falha. Validação física (boot real, hibernação, Telegram real, detector na sessão) pendente. **Checkpoint:** CP6. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Motor de automação inteligente de perfis (`/inteligente`) e agendamentos de energia/aplicativos com proteção configurável por agendamento, detecção de tarefas/compilações/downloads/arquivos não salvos e preservação de agendamentos confirmados mesmo após expiração de novos comandos (`D7`, `D11`, `D12`, `D20`).

**Pré-requisito:** CP5 aprovado (`N5` concluída).

## Subfases
- [x] **N6.1** **Decidir políticas padrão de automação e agendamento:** definir a política padrão sugerida ao criar um agendamento (`aguardar conclusão`, `aguardar prazo e hibernar`, `solicitar autorização` ou `cancelar`), a precedência entre seleção manual de perfil e `/inteligente`, e o conjunto inicial de gatilhos padrão (`D7`, `D12`, `Em aberto`).
- [x] **N6.2** Implementar detector de trabalho em andamento (`IDetectorAtividade`): verificar agentes ativos (`N5`), compilações e downloads detectáveis, estado de arquivos potencialmente não salvos e marcar explicitamente quando o término não puder ser confirmado (`D11`, `D12`).
- [x] **N6.3** Implementar motor de agendamentos protegidos por item (`D11`, `D12`): agendar desligar, reiniciar, hibernar, suspender ou ações de apps por horário fixo, intervalo ou conclusão de todos os agentes, permitindo consultar e cancelar agendamentos e confirmar retorno pós-reinício (`D11`).
- [x] **N6.4** Implementar as 4 políticas individuais por agendamento quando o horário chegar com trabalho ativo: aguardar conclusão, aguardar prazo configurável e hibernar (validando disponibilidade da hibernação), pedir autorização pelo Telegram ou cancelar (`D12`).
- [x] **N6.5** Implementar o avaliador de regras do perfil `/inteligente` (gatilhos por horário, energia tomada/bateria, nível de bateria, carga de CPU, agentes ativos, estado da tampa e ociosidade), respeitando a precedência definida em `N6.1` (`D7`).
- [x] **N6.6** Garantir persistência transacional dos agendamentos confirmados para que sobrevivam à regra `D20` (comandos vencidos descartados sem cancelar agendamentos confirmados) e a reinícios do serviço (`D11`, `D20`).
- [x] **N6.7** Criar testes xUnit com relógio simulado cobrindo cada uma das 4 políticas de `D12`, estado desconhecido de tarefa, precedência manual vs `/inteligente`, disparo "quando todos os agentes terminarem" e preservação de agendamentos sob expiração `D20`, sem ações reais de energia (`D7`, `D11`, `D12`, `D20`).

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

## Evidências das correções do CP6 (auditoria A1–A10)

Validação: `dotnet build NotebookBot.sln -c Release --no-incremental` com 0 avisos e 0 erros; `dotnet test` em Release executado 3 vezes, 254/254 aprovados em cada execução (TRX: `TestResults/CP6-correcoes.trx`). Nenhum teste toca energia, tela, processo ou rede reais (energia, tela, processos, detector, relógio e transporte são falsos).

| Item | Correção | Arquivos | Testes de regressão (`tests/NotebookBot.Tests/N6AgendamentosProtegidosTests.cs`) |
|---|---|---|---|
| A1 | Toda transição é condicional (`AtualizarSe`: compare-and-set sob a trava; estado esperado e não terminal); `Cancelar` e `AutorizarAsync` não sobrescrevem estado alterado; `AutorizarAsync` serializa com o ciclo | `src/NotebookBot.Core/Automacoes/GerenciadorAgendamentosProtegidos.cs` | `A1_CancelarDuranteAEsperaDoDetector_ImpedeAExecucao`, `A1_CancelarDepoisDeConcluidoOuFalhou_ERecusadoSemMudarOEstado`, `A1_AutorizarEsperaOCicloEnaoReexecutaAgendamentoJaCancelado` |
| A2 | Resultado real da contagem de 30 s via `ContagemConcluida` por ID: falha vira `Falhou` com motivo e aviso; sucesso permanece `Disparando` até a recuperação | idem | `A2_ContagemQueTerminaComFalha_...`, `A2_ContagemQueTerminaComSucesso_...` |
| A3 | Recuperação compara o instante de "Disparando" com o início do boot (`IProvedorInicioSistema`, N5): boot posterior conclui reiniciar/desligar com as mensagens definidas; sem boot novo vira `Interrompido` com incerteza; hibernar/suspender registram o resultado ao retornar | idem; `ConfiguracaoServicoNotebookBot.cs` (injeta o provedor) | `ReinicioDoServico_...ReiniciarViraConcluido...`, `A3_DesligarComBootPosterior_...`, `A3_SoOServicoReiniciou_...`, `A3_HibernarESuspender_...` |
| A4 | Outbox persistida (`AvisoPendente`, campo `Avisos` do estado); worker envia cada aviso no seu próprio try e reenvia no ciclo seguinte; a janela de 15 min só começa no envio bem-sucedido do pedido (`AutorizacaoSolicitadaEmUtc` preenchido em `MarcarAvisoEnviado`) | `ModelosAgendamentoProtegido.cs`, `GerenciadorAgendamentosProtegidos.cs`, `src/NotebookBot.Service/Automacoes/MonitorAutomacoesWorker.cs` | `A4_PedidoDeAutorizacaoQueFalhaNoEnvio_...`, `A4_AvisoPosReinicioQueFalhaNoEnvio_...`, `A4_FalhaEmUmAvisoNaoImpedeOEnvioDosDemais` |
| A5 | JSON ilegível ou entrada inválida vai para `agendamentos-protegidos.corrompido-yyyyMMddHHmmss.json`, estado vazio e aviso único na outbox; gravação com `FileStream` + `Flush(true)` antes do `Move`; `.tmp` órfãos removidos | `RepositorioAgendamentosProtegidos.cs` | `A5_ArquivoIlegivel_...`, `A5_EntradaInvalida_...` |
| A6 | `MigrarAgendamentosLegados`: abrir vira `AbrirAplicativo`, fechar vira `FecharAplicativo` (sempre pede autorização), preservando horário; legados marcados `Migrado` e laço antigo desligado (`AgendadorLegadoAtivo`); executado no início e a cada ciclo do worker (idempotente) | `GerenciadorAplicativosEAgentes.cs`, `ModelosAplicativos.cs`, `GerenciadorAgendamentosProtegidos.cs`, `MonitorAutomacoesWorker.cs` | `A6_AgendamentosLegadosDaN5_SaoMigradosELacoAntigoFicaDesligado` |
| A7 | Prazo de espera vencido na parada usa a tolerância de 5 min; acima vai para `AtrasadoAguardandoDecisao`; `RecuperarAposInicioAsync` zera `CiclosOciososConsecutivos` | `GerenciadorAgendamentosProtegidos.cs` | `A7_PrazoVencidoDuranteParadaAcimaDaTolerancia_...`, `A7_PrazoVencidoDentroDaTolerancia_...` |
| A8 | `AplicarPerfilAsync` serializado por `SemaphoreSlim` com a precedência conferida dentro da seção; /inteligente só assume "equilibrado" com tomada e bateria conhecidas (senão mantém o perfil atual) | `src/NotebookBot.Core/Energia/GerenciadorPerfisEnergia.cs`, `AutomacaoInteligente.cs` | `A8_AplicacaoAutomaticaNaoSobrescreveEscolhaManual...`, `A8_Inteligente_SemRegraESensoresDesconhecidos_...`, `AvaliadorInteligente_RegrasNaOrdemDoItem12_...` (ajustado) |
| A9 | HH:mm inexistente (início do horário de verão) é recusado com mensagem; ambíguo usa a primeira ocorrência e informa; fuso lido a cada uso (`Func<TimeZoneInfo>`) no agendador e no /inteligente | `InterpretadorAgendamento.cs`, `GerenciadorAgendamentosProtegidos.cs`, `AutomacaoInteligente.cs` | `A9_HorarioInexistente...`, `A9_HorarioAmbiguo...`, `A9_FusoEhLidoACadaUso...` (fuso customizado com horário de verão) |
| A10 | Gateway só lê os agendamentos confirmados depois das checagens de chat privado e dono; qualquer exceção vira lista vazia mais log | `src/NotebookBot.Core/Telegram/GatewayTelegram.cs` | `A10_GatewayNaoLeOsAgendamentos...` |
| Extra | DI real resolve `RoteadorComandosTelegram` e prova que `/agendamentos` chega ao gerenciador protegido | `ConfiguracaoServicoNotebookBot.cs` | `DiReal_ResolveRoteadorEComandoAgendamentosChegaAoGerenciadorProtegido` |

### Lacunas conhecidas (validação física pendente)
- Boot real do Windows após reiniciar/desligar agendado (a comparação usa `ProvedorInicioSistemaWindows`; testada só com provedor falso).
- Hibernação real indisponível neste host: o caminho de hibernar/suspender é validado apenas com energia simulada.
- Telegram real (entrega, falha de rede e reenvio da outbox) validado só com transporte simulado.
- Detector de atividade real em sessão do usuário (parte A) não exercitado junto com o agendador fora da DI.

## Aceite (CP6)
- [x] `100%` dos testes xUnit de agendamento e `/inteligente` passam com relógio falso avançando cenários determinísticos (mínimo 1 caso por política de `D12` + caso de estado desconhecido + caso de preservação `D20`).
- [x] Decisões pendentes de `N6.1` ficam registradas no código e na documentação de configuração padrão antes de qualquer entrega em `src/`.
- [x] Nenhuma transição real de desligamento, reinício, suspensão ou hibernação ocorre na execução da suíte.

### Auditoria do coordenador (13/12/2026)
- Execução em duas partes paralelas com contrato fixo: parte A (detector de atividade) pelo Grok `grok-4.7`/high numa worktree; parte B (agendador e `/inteligente`) por Claude Sonnet numa worktree. Integração no `main` com conflito só no arquivo de contrato (versões idênticas na semântica) e ajuste do teste de DI para o detector real.
- Rodada 1 reprovou a parte B: corrida entre cancelar e o ciclo, contagem de 30 s com falha presa em `Disparando`, mensagens pós-reinício sem comparar o boot, avisos perdidos sem reenvio, JSON corrompido sobrescrito, agendador legado da N5 ainda ativo, prazo vencido durante suspensão, aplicação automática de perfil sobrescrevendo escolha manual, horário de verão e leitura de agendamentos antes da autorização.
- Rodada 2 aprovou após conferência do código (transição condicional, resultado real da contagem, outbox persistido, quarentena), do build Release sem avisos e de 3 execuções da suíte completa.
