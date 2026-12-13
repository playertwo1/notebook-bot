# N8 — Interface Completa Windows e Telegram

**Estado:** Não iniciada. **Checkpoint:** CP8. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Experiência completa e unificada em português brasileiro no Windows (painel compacto da bandeja estilo OpenUsage + janela completa Windows 11 com temas AMOLED/Escuro/Claro e 40 telas de referência implementadas) e no Telegram (comandos tradicionais + painel interativo fixado com submenus e atualização manual/por evento) (`D3`, `D18`, `D19`, `D23`, `D24`, `D26`).

**Pré-requisito:** CP7 aprovado (`N7` concluída).

## Subfases
- [ ] **N8.1** **Alinhar fidelidade visual e acessibilidade:** mapear as 40 pranchas aprovadas em [docs/referencias/telas/index.html](../../referencias/telas/index.html) para views/componentes WPF e mensagens Telegram, definindo tokens de cor (AMOLED, Escuro, Claro, destaque personalizável) e metas de baixo consumo em segundo plano (`D19`, `D24`, `D26`).
- [ ] **N8.2** Implementar ícone de bandeja com indicador visual de estado (conectado, alerta, modo autônomo/IA, offline) e painel compacto flutuante ao clicar, inspirado no OpenUsage, com ações rápidas e resumo essencial (`D19`, `D23`, `D24`).
- [ ] **N8.3** Implementar janela completa do dashboard **Notebook Bot** no WPF: visão geral com cards reorganizáveis, status completo, gráficos em tempo real, energia, saúde da bateria, aplicativos favoritos/detalhe, agentes/cotas, perfis/editor, automações/agendamentos, central de alertas, histórico/relatórios, tela/tampa/modos e configurações (`D19`, `D24`, `D26`).
- [ ] **N8.4** Implementar suporte aos temas **Claro**, **Escuro** e **AMOLED**, seleção de cor de destaque e indicadores de saúde/desempenho por cores sem travar a thread de UI quando o serviço estiver desconectado (`D19`, `D24`).
- [ ] **N8.5** Implementar interface completa no Telegram em pt-BR: painel interativo fixado na conversa privada (`D18`), `/status` resumido com botões de detalhes e `/statuscompleto` detalhado (`D3`), submenus por categoria (energia, tela/tampa, perfis, apps/agentes, histórico/relatórios, confirmações) com botão voltar e atualização na mesma mensagem apenas manualmente ou em eventos relevantes — sem atualização periódica contínua (`D3`, `D18`).
- [ ] **N8.6** Implementar fluxos visuais de estados críticos no Windows e Telegram: sem conexão/offline, comando expirado (`D20`), acesso recusado (`D10`) e alertas críticos (`D4`), garantindo ausência absoluta de `/ligar` (`D17`).
- [ ] **N8.7** Criar testes xUnit para ViewModels/formatação de mensagens/máquina de navegação do painel fixado no Telegram (validando textos em pt-BR, callbacks, ausência de `/ligar`, regras de atualização manual `D3` e troca de temas) com backend IPC/Telegram simulado (`D3`, `D17`, `D18`, `D19`).

## Aceite (CP8)
- Todas as telas Windows e fluxos Telegram correspondentes às 40 referências aprovadas (`D26`) estão implementados e ligados aos contratos reais do `Core`/`Service` via IPC (excluindo apenas telas exclusivas do instalador/manutenção de `N9` caso sejam entregues lá, devidamente rastreadas).
- Testes automatizados de ViewModels e roteamento/renderização de menus Telegram passam 100% em `Release` sem token real nem execução de energia real.
- Inspeção confirma conformidade com `D3` (sem polling visual contínuo de edição de mensagem), `D17` (sem `/ligar`), `D18` (painel fixado + voltar em pt-BR) e `D23` (nome **Notebook Bot**).
