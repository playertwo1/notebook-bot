# N8 — Interface Completa Windows e Telegram

**Estado:** Concluída no escopo automatizado em 14/12/2026 (CP8 aprovado após auditoria independente, `511/511` em `TestResults/CP8-final-1.trx`, `-2` e `-3`; validação física pendente). **Checkpoint:** CP8. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Experiência completa e unificada em português brasileiro no Windows (painel compacto da bandeja estilo OpenUsage + janela completa Windows 11 com temas AMOLED/Escuro/Claro e 40 telas de referência implementadas) e no Telegram (comandos tradicionais + painel interativo fixado com submenus e atualização manual/por evento) (`D3`, `D18`, `D19`, `D23`, `D24`, `D26`).

**Pré-requisito:** CP7 aprovado (`N7` concluída).

## Subfases
- [x] **N8.1** **Alinhar fidelidade visual e acessibilidade:** mapear as 40 pranchas aprovadas em [docs/referencias/telas/index.html](../../referencias/telas/index.html) para views/componentes WPF e mensagens Telegram, definindo tokens de cor (AMOLED, Escuro, Claro, destaque personalizável) e metas de baixo consumo em segundo plano (`D19`, `D24`, `D26`).
- [x] **N8.2** Implementar ícone de bandeja com indicador visual de estado (conectado, alerta, modo autônomo/IA, offline) e painel compacto flutuante ao clicar, inspirado no OpenUsage, com ações rápidas e resumo essencial (`D19`, `D23`, `D24`).
- [x] **N8.3** Implementar janela completa do dashboard **Notebook Bot** no WPF: visão geral com cards reorganizáveis, status completo, gráficos em tempo real, energia, saúde da bateria, aplicativos favoritos/detalhe, agentes/cotas, perfis/editor, automações/agendamentos, central de alertas, histórico/relatórios, tela/tampa/modos e configurações (`D19`, `D24`, `D26`).
- [x] **N8.4** Implementar suporte aos temas **Claro**, **Escuro** e **AMOLED**, seleção de cor de destaque e indicadores de saúde/desempenho por cores sem travar a thread de UI quando o serviço estiver desconectado (`D19`, `D24`).
- [x] **N8.5** Implementar interface completa no Telegram em pt-BR: painel interativo fixado na conversa privada (`D18`), `/status` resumido com botões de detalhes e `/statuscompleto` detalhado (`D3`), submenus por categoria (energia, tela/tampa, perfis, apps/agentes, histórico/relatórios, confirmações) com botão voltar e atualização na mesma mensagem apenas manualmente ou em eventos relevantes — sem atualização periódica contínua (`D3`, `D18`).
- [x] **N8.6** Implementar fluxos visuais de estados críticos no Windows e Telegram: sem conexão/offline, comando expirado (`D20`), acesso recusado (`D10`) e alertas críticos (`D4`), garantindo ausência absoluta de `/ligar` (`D17`).
- [x] **N8.7** Criar testes xUnit para ViewModels/formatação de mensagens/máquina de navegação do painel fixado no Telegram (validando textos em pt-BR, callbacks, ausência de `/ligar`, regras de atualização manual `D3` e troca de temas) com backend IPC/Telegram simulado (`D3`, `D17`, `D18`, `D19`).

## Decisões N8.1 (coordenador, 13/12/2026)

1. **Tokens de tema** (extraídos das pranchas SVG aprovadas; fonte `Segoe UI Variable`/`Segoe UI`):

   | Token | Escuro (06) | Claro (37) | AMOLED (38) |
   |---|---|---|---|
   | Fundo da janela | `#0C1113` | `#F2F6F5` | `#000000` |
   | Superfície/lateral | `#131D20` | `#F8FBFA` | `#080B0D` |
   | Cartão | `#192528` | `#FFFFFF` | `#0F1417` |
   | Borda | `#253539` | `#D4E0DC` | `#1D282B` |
   | Texto | `#EDF5F3` | `#14201D` | `#F3FAF8` |
   | Texto secundário | `#889B97` | `#5B6C67` | `#7F928E` |
   | Destaque (padrão, personalizável) | `#3EE4A8` | `#12A36F` | `#45EBA9` |
   | Fundo do destaque | `#113328` | `#DCF4EA` | `#0E2D23` |
   | Roxo (IA/agentes) | `#9B8AFF` | `#6D5AE6` | `#A796FF` |
   | Azul (RAM/info) | `#58A6FF` | `#2B74DA` | `#64B0FF` |
   | Âmbar (atenção) | `#F5B851` | `#C97A12` | `#F7BE59` |
   | Vermelho (crítico) | `#F26B6B` | `#C93C3C` | `#F26B6B` |

   Cor de destaque personalizável por uma lista fechada (verde padrão, azul, roxo, âmbar) com contraste AA conferido nos três temas.
2. **Mapa das 40 pranchas:** N8 entrega as telas 05–30, 37, 38, 39 e 40 (Windows e Telegram). As telas 01–04 (instalador e assistente) e 31–36 (manutenção) ficam na N9, onde as funções existem; a N8 deixa a navegação e os espaços previstos.
3. **Dados da UI só por IPC:** a bandeja não lê arquivos do serviço. Uma consulta nova `ConsultarPainel` devolve um DTO único e versionado (status, perfis, agendamentos, avisos recentes, apps/agentes e séries curtas); ações da janela (apagar tela, aplicar perfil, cancelar agendamento) vão pelo IPC autenticado existente. Desligar, reiniciar, hibernar e suspender pela janela exigem confirmação local explícita e reutilizam a contagem de 30 s.
4. **Atualização (`D3`, `D19`):** painel compacto e janela atualizam ao abrir, por botão "Atualizar" e por evento relevante do serviço; gráficos "em tempo real" atualizam a cada 5 s só com a janela visível e param quando minimizada ou oculta. Nada de timer com a janela fechada.
5. **Telegram (`D18`):** um painel fixado por conversa, editado na mesma mensagem (`editMessageText`) por botão ou evento relevante, nunca por timer; submenus Energia, Tela e tampa, Perfis, Apps e agentes, Agendamentos, Histórico e relatórios, com botão "Voltar". Botões de navegação são leitura; ações críticas continuam na confirmação de uso único de 60 s.
6. **Ícone da bandeja:** quatro estados (conectado, modo IA/autônomo, alerta, sem contato/erro) com o mesmo desenho e ponto colorido, como na prancha 05.

## Aceite (CP8)
- Todas as telas Windows e fluxos Telegram correspondentes às 40 referências aprovadas (`D26`) estão implementados e ligados aos contratos reais do `Core`/`Service` via IPC (excluindo apenas telas exclusivas do instalador/manutenção de `N9` caso sejam entregues lá, devidamente rastreadas).
- Testes automatizados de ViewModels e roteamento/renderização de menus Telegram passam 100% em `Release` sem token real nem execução de energia real.
- Inspeção confirma conformidade com `D3` (sem polling visual contínuo de edição de mensagem), `D17` (sem `/ligar`), `D18` (painel fixado + voltar em pt-BR) e `D23` (nome **Notebook Bot**).

## Auditoria e fechamento do CP8 (14/12/2026)

**Entregue (automatizado):**
- Contrato único `ContratosPainel.cs` (DTO `PainelServicoIpc` versionado, `AcaoPainel`, `ISinalPainel`) e mensagens IPC 18–22 (`SolicitarPainel`, `Painel`, `SolicitarAcaoPainel`, `ResultadoAcaoPainel`, `PainelInvalidado`), com expiração de 60 s (`D20`) e anti-replay por id.
- Serviço: `MontadorPainelServico` (fontes e séries em paralelo com orçamento total de 2 s; relatório do dia em cache de 60 s; leitura indisponível sai como nula e origem `Indisponível`, nunca 0) e `ProcessadorAcoesPainel` (confirmação local obrigatória; desligar, reiniciar, hibernar e suspender sempre pela contagem cancelável de 30 s; hibernação indisponível recusada antes da contagem e nunca convertida em desligar; fechar aplicativo mantém a regra N5 de tarefa ativa).
- Bandeja WPF: ícone com quatro estados sincronizado por evento (conexão e `PainelInvalidado`, sem timer), painel compacto, janela completa com as páginas da N8, temas Escuro, Claro e AMOLED com destaque em lista fechada; gráficos a cada 5 s só com a janela visível; tempo esgotado em ação informa resultado desconhecido.
- Telegram: painel fixado por conversa (`/painel`), submenus com Voltar, reedição só por botão ou sinal com janela mínima de 30 s e uma reedição agendada no fim da janela (cancelada ao parar o serviço), tela aberta preservada (`painel-telegram.json` v2); ações `painel:acao:*` passam pela confirmação de uso único de 60 s.

**Revisão independente (sem histórico, só leitura):** reprovou a primeira versão com 13 achados. Corrigidos e cobertos em `N8CorrecoesAuditoriaTests.cs` (26 testes) e `N8PainelTelegramTests.cs`: ícone preso em "sem contato"; hibernar e suspender sem contagem; aplicativos sempre "Autorizado"; DI sem teste de resolução (agora `ValidateOnBuild` resolvendo `ServidorIpcNamedPipe`, `MontadorPainelServico`, `ProcessadorAcoesPainel`, `GatewayTelegram` e o cliente real da bandeja); callback sem horário (o Telegram não informa o horário do clique: a navegação é leitura e a expiração `D20` das ações é garantida pela confirmação de 60 s); montagem que podia bloquear o IPC; "nada foi confirmado" em ação de resultado desconhecido; tela desconhecida mostrada como acesa; exceções não observadas no envio de `PainelInvalidado`; texto do painel compacto. Também corrigido: `Dispose` síncrono em objeto só `IAsyncDisposable` ao sair da bandeja.

**Conferências de integração:** `ClientePainelBandejaIpc` → `GerenciadorConexaoIpcBandeja` → `ClienteIpcNamedPipe` (pipe real nos testes `N8PainelIpcTests`); `JanelaPrincipalViewModel` e `PainelCompactoViewModel` assinam `IClientePainelBandeja.PainelInvalidado`; `TelegramPollingWorker.StopAsync` chama `GatewayTelegram.EncerrarPainel`. Nenhum `/ligar` nem Wake-on-LAN em texto, botão ou comando (`D17`).

**Riscos residuais aceitos:** `ConfirmadoLocalmente` é afirmado pelo cliente autenticado do pipe (os limites impostos pelo serviço são `D20`, anti-replay em memória e a contagem cancelável de 30 s); o anti-replay não sobrevive a reinício do serviço; o painel do Telegram pode ficar até 30 s atrás do último evento.

**Pendências:**
- Cartões reorganizáveis da visão geral (N8.3) não foram implementados; levados para a N9.
- As telas 01–04 e 31–36 ficam na N9 (decisão N8.1 item 2).
- Regressões não foram reexecutadas contra a base anterior para provar que falhavam antes da correção.

**Validação física pendente:** bandeja e janela WPF reais no Galaxy Book6 Pro (renderização, DPI, temas, ícone), painel fixado com Telegram real (`editMessageText`, `pinChatMessage`), ações de energia reais pela janela e conferência visual final contra as 40 pranchas.

