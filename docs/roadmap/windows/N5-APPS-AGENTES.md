# N5 — Aplicativos e Agentes

**Estado:** Não iniciada. **Checkpoint:** CP5. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Gerenciamento completo de aplicativos previamente autorizados (incluindo os 8 de `D1`), grupos, inicialização com Windows, recuperação pós-falha, acompanhamento de agentes/tarefas e integração com OpenUsage, com proteção contra encerramento durante trabalhos ativos (`D1`, `D5`, `D11`).

**Pré-requisito:** CP4 aprovado (`N4` concluída).

## Subfases
- [ ] **N5.1** **Validar integrações e decidir confirmações pendentes:** mapear como inspecionar estado, tarefas ativas/concluídas/aguardando aprovação e cotas (OpenUsage) dos 8 aplicativos (`T3 Code`, `OpenUsage`, `Lumen`, `Claude`, `Codex`, `Antigravity`, `Orca`, `Hermes Agent`) e definir a regra quando houver confirmação pendente em fechamento agendado (`D1`, `D5`, `Em aberto`).
- [ ] **N5.2** Implementar no `Core`/`Service` o catálogo de aplicativos autorizados (allowlist editável pelo Telegram somente entre apps autorizados), grupos nomeados e política de inicialização/restauração pós-reinício (`D5`, `D11`).
- [ ] **N5.3** Implementar operações de processo via sessão interativa (`Tray` + IPC): abrir, fechar, reiniciar, abrir/fechar todos os favoritos ou grupo, listar processos abertos com CPU/GPU/RAM individuais quando disponíveis e detectar travamento/saída inesperada (`D5`, `D13`).
- [ ] **N5.4** Implementar guardião de recuperação automática de apps autorizados após queda inesperada e agendamentos individuais de abertura/fechamento (`D5`).
- [ ] **N5.5** Implementar monitor de agentes e integração OpenUsage: acompanhar agentes em execução, consumo por agente, estado das tarefas (em execução, concluídas, aguardando intervenção), alertas de falta de resposta e consulta de cotas via OpenUsage com degradação explícita quando uma integração estiver indisponível (`D5`).
- [ ] **N5.6** Implementar bloqueios de segurança de trabalho ativo: exigir confirmação antes de fechar aplicativos configurados, impedir fechamento automático quando houver tarefas ativas e alertar antes de desligar/reiniciar (`D5`, `D11`).
- [ ] **N5.7** Criar testes xUnit com `IGerenciadorProcessos` e `IProvedorAgentes` simulados cobrindo os 22 recursos de `D5` (grupos, allowlist estrita, bloqueio por tarefa ativa, recuperação simulada, estado desconhecido de integração e zero disparo real de executáveis) (`D5`).

## Aceite (CP5)
- Suíte xUnit cobre todos os fluxos de `D5` (allowlist, grupos, recuperação, proteção contra fechamento com tarefa ativa e leitura simulada do OpenUsage) com 100% de aprovação.
- Tentativa de abrir ou editar aplicativo fora da lista previamente autorizada é rejeitada com log e aviso claro (`D5`, `D10`).
- Nenhum aplicativo real do usuário é fechado ou reiniciado durante a execução automatizada dos testes.
