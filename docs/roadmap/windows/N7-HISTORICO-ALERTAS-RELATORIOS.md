# N7 — Histórico SQLite, Alertas e Relatórios

**Estado:** Concluída no escopo automatizado em 13/12/2026 — **CP7 aprovado pelo coordenador** após uma rodada de correções, `426/426` em `TestResults/CP7-final-1.trx`, `-2` e `-3` (3 execuções seguidas sem falha, build Release sem avisos). Validação física pendente. **Checkpoint:** CP7. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Banco SQLite 100% local com retenção de 90 dias para amostras detalhadas e resumos diários/mensais permanentes, motor completo dos 26 avisos/relatórios (`D4`), cálculos de consumo/custo/saúde da bateria, geração de gráficos para Telegram e exportação em PDF e CSV (`D4`, `D8`, `D9`, `D21`).

**Pré-requisito:** CP6 aprovado (`N6` concluída).

## Subfases
- [x] **N7.1** **Decidir limiares padrão de alertas e tarifas:** definir valores iniciais configuráveis para temperatura alta, CPU/RAM > 90% prolongado (janela de tempo), pouco espaço no SSD, consumo anormal, tarifa padrão em reais (R$/kWh) e política de anti-spam/cooldown de alertas (`D4`, `D8`, `Em aberto`).
- [x] **N7.2** Implementar camada SQLite local com migrações versionadas para amostras detalhadas (energia, bateria, CPU/GPU/RAM/SSD, temperaturas, rede, tempo por aplicativo/tela/tomada/bateria, eventos/falhas) e tabelas permanentes de resumo diário e mensal (`D8`, `D9`, `D21`).
- [x] **N7.3** Implementar rotina de consolidação e expurgo irreversível (mão única) para amostras com mais de 90 dias, preservando intactos os resumos diários e mensais (`D9`).
- [x] **N7.4** Implementar motor dos 26 avisos e relatórios (`D4`): eventos de inicialização/desligamento/reinício/suspensão/retorno/falha inesperada, carregador/bateria/saúde, temperatura/CPU/RAM/SSD/app excessivo, rede/Wi-Fi/retorno de offline, app fechado/sem resposta/confirmação de abertura e relatórios diário, semanal e resumo ao desligar (`D4`, `D11`).
- [x] **N7.5** Implementar analítico histórico (`D8`): watts instantâneos e média horária, consumo diário/semanal/mensal, custo estimado em reais, comparativo entre perfis e períodos (hoje, ontem, 7 dias), ranking por aplicativo, autonomia estimada, saúde/desgaste/ciclos/velocidade da bateria e proteção Samsung quando acessível, separando `Medido` de `Estimado` (`D8`).
- [x] **N7.6** Implementar renderizador local de gráficos em imagem (energia, descarga, temperaturas, CPU, GPU, RAM) para envio no Telegram e exportadores **PDF** e **CSV** sem chamadas a serviços externos (`D8`, `D21`).
- [x] **N7.7** Criar testes xUnit com banco SQLite temporário por teste validando: retenção exata de 90 dias vs. resumos permanentes, disparo e cooldown dos 26 tipos de aviso em cenários simulados, cálculos de custo/comparativos e geração válida de arquivos PNG/PDF/CSV sem dados reais (`D4`, `D8`, `D9`).

## Decisões N7.1 (coordenador, 13/12/2026)

Valores iniciais, todos configuráveis e persistidos. Cada valor exibido carrega a origem: **Medido** (sensor/Windows), **Estimado** (cálculo) ou **Indisponível** (sem fonte; nunca zero nem omitido em silêncio).

1. **Banco:** SQLite local (`Microsoft.Data.Sqlite`) em `historico.db` no diretório de dados, ACL igual aos demais arquivos, migrações versionadas por `PRAGMA user_version`, WAL ligado.
2. **Amostragem:** amostra detalhada a cada 60 s a partir do snapshot de telemetria existente; eventos (energia, rede, apps, alertas) gravados quando ocorrem.
3. **Retenção (`D9`):** amostras e eventos detalhados com mais de 90 dias são removidos após a consolidação do dia; resumos diários e mensais nunca são removidos. A consolidação de um dia só ocorre depois que o dia local terminou e é idempotente; o expurgo nunca apaga dia ainda não consolidado.
4. **Limiares dos avisos (`D4`):**
   - bateria baixa 20%, crítica 10% (fixos por `D4`);
   - carga no limite: ao atingir o limite configurado (padrão 80%, ou o da proteção Samsung quando legível);
   - consumo anormal: descarga média na bateria ≥ 2× a média dos últimos 7 dias por 10 min (Estimado);
   - degradação: saúde < 80% ou queda ≥ 2 pontos em 30 dias;
   - temperatura alta: ≥ 90 °C por 2 min no sensor disponível;
   - CPU > 90% por 5 min; RAM > 90% por 5 min;
   - SSD com < 10% livre ou < 20 GB livres;
   - app com consumo excessivo: processo autorizado > 50% CPU por 10 min ou > 4 GB de RAM.
5. **Anti-spam:** cooldown de 30 min por tipo e chave (crítico: 10 min); o aviso só se rearma depois que a condição ficar normal por 2 min.
6. **Indisponibilidade (`D4`, `D16`):** desligamento inesperado e travamento são **inferidos no retorno** (marcador de encerramento limpo + heartbeat gravado a cada 60 s); queda de internet é avisada **no retorno**, com a duração. As mensagens dizem explicitamente que não há observador externo.
7. **Relatórios:** diário às 22:00 locais (dia corrente), semanal domingo às 20:00, resumo ao desligar dentro do fluxo de desligamento existente.
8. **Custo:** tarifa padrão **R$ 0,80/kWh**, sempre rotulada Estimado. Watts só são Medidos quando a bateria reporta taxa de descarga; na tomada, consumo é Indisponível salvo estimativa explicitamente rotulada.
9. **Gráficos e exportação:** PNG gerado localmente (`ScottPlot`, MIT), PDF local (`PDFsharp`, MIT) com os mesmos gráficos e tabela; CSV em UTF-8 com BOM, separador `;`, vírgula decimal e cabeçalho em pt-BR (abre direto no Excel pt-BR), com coluna `origem`. Nenhuma chamada externa.

## Aceite (CP7)
- [x] Suíte xUnit valida em SQLite isolado: expurgo de registros com `> 90 dias` mantendo resumos diários/mensais íntegros (`D9`), emissão simulada de todas as 26 categorias de `D4` e geração não vazia de gráficos, CSV e PDF (`D8`).
- [x] Avisos relacionados a desligamento inesperado e indisponibilidade de rede deixam explícita a limitação física de detecção sem observador externo (`D4`, `D16`).
- [x] Zero dados reais de máquina ou envio externo ocorrem nos testes; todo banco temporário é limpo ao final.

### Entrega e auditoria do coordenador (13/12/2026)
- **Divisão:** três partes paralelas com contrato fixo (`ContratosHistorico.cs`), cada uma por Claude Haiku numa worktree: P1 histórico SQLite, retenção e analítico; P2 central dos 26 avisos; P3 gráficos PNG (ScottPlot 5.1.59, MIT), PDF (PDFsharp 6.2.4, MIT — a 6.5.0 passou a AGPL-3.0 com aceite obrigatório) e CSV, com `/grafico`, `/relatorio` e `/exportar`.
- **Revisão independente (Claude Sonnet, sem histórico) reprovou as três partes.** Confirmados no código e corrigidos:
  - amostra atrasada reabria dia consolidado e regravava o resumo permanente só com o que sobrou (quebra de `D9`); agora dia consolidado é imutável e a amostra é descartada e contada; instantes fora de [agora − 2 dias, agora + 5 min] também;
  - quebra de contrato entre central e analítico: a central gravava a chave `D4-NN|…` e o analítico procurava o nome do tipo, então reinícios e desligamentos contavam sempre zero;
  - avisos 4 e 5 (suspensão e retorno) sem gatilho em produção; agora o lifetime do serviço recebe os eventos de energia do Windows (`OnPowerEvent`);
  - consumo anormal (aviso 11) nunca fechava a janela de 10 min com o coletor real;
  - críticos podiam se perder por cooldown; outbox sem limite, expiração nem backoff, segurando o lock durante o HTTP; falso positivo de desligamento inesperado quando o próprio bot desligava; resumo ao desligar emitido no início de uma contagem cancelável; relatórios perdidos com o notebook fora às 22h;
  - limites do Telegram (texto em partes de 4.000 caracteres, foto 10 MB, documento 50 MB, 1.500 pontos por série, timeout de 30 s, falha parcial informada), fonte do PDF com alternativa, valores pequenos nunca exibidos como `0`.
- **Achado da integração:** os testes de host real do CP2 passaram a falhar de forma intermitente porque o aviso de início e os avisos derivados dos coletores reais disputavam o `sendMessage` falso. Os hosts desses testes agora usam uma central de avisos de teste; com isso, 3 execuções seguidas sem falha.
- **Conferido pelo coordenador:** transações de escrita do SQLite são `BEGIN IMMEDIATE` (verificado com duas conexões em banco temporário; o achado contrário da revisão era falso positivo); nenhuma escrita em `C:\ProgramData\NotebookBot` durante a suíte; DI real registra o SQLite, o analítico, a central e os workers.
- **Novos comandos:** `/grafico`, `/relatorio`, `/exportar`, `/tarifa` e `/avisos` (ligar/desligar tipos; 6, 9 e 13 não podem ser desligados), todos pelo gateway real com dono, conversa privada e expiração de 60 s.

### Validação física pendente (não coberta pela suíte)
- Eventos reais de suspensão, hibernação e retorno no serviço instalado (avisos 4 e 5).
- Envio real de foto e documento pela Bot API (`sendPhoto`, `sendDocument`) e aparência dos PNG e do PDF.
- Inferência de desligamento inesperado após queda real de energia e de offline após perda real de rede.
- Relatórios diário e semanal no horário real, com o notebook suspenso no horário.
- Leituras reais de taxa de descarga para o aviso de consumo anormal e o custo estimado.

### Limitações conhecidas
- Tempo por aplicativo, tela ligada/apagada e comparação entre perfis aparecem como `Indisponível` (sem fonte ainda).
- Suspensão e hibernação têm o mesmo texto: o evento do Windows não distingue as duas.
- Entrega dos avisos é "pelo menos uma vez": uma queda entre o envio e a gravação pode repetir um aviso.
