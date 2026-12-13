# N7 — Histórico SQLite, Alertas e Relatórios

**Estado:** Não iniciada. **Checkpoint:** CP7. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Banco SQLite 100% local com retenção de 90 dias para amostras detalhadas e resumos diários/mensais permanentes, motor completo dos 26 avisos/relatórios (`D4`), cálculos de consumo/custo/saúde da bateria, geração de gráficos para Telegram e exportação em PDF e CSV (`D4`, `D8`, `D9`, `D21`).

**Pré-requisito:** CP6 aprovado (`N6` concluída).

## Subfases
- [ ] **N7.1** **Decidir limiares padrão de alertas e tarifas:** definir valores iniciais configuráveis para temperatura alta, CPU/RAM > 90% prolongado (janela de tempo), pouco espaço no SSD, consumo anormal, tarifa padrão em reais (R$/kWh) e política de anti-spam/cooldown de alertas (`D4`, `D8`, `Em aberto`).
- [ ] **N7.2** Implementar camada SQLite local com migrações versionadas para amostras detalhadas (energia, bateria, CPU/GPU/RAM/SSD, temperaturas, rede, tempo por aplicativo/tela/tomada/bateria, eventos/falhas) e tabelas permanentes de resumo diário e mensal (`D8`, `D9`, `D21`).
- [ ] **N7.3** Implementar rotina de consolidação e expurgo irreversível (mão única) para amostras com mais de 90 dias, preservando intactos os resumos diários e mensais (`D9`).
- [ ] **N7.4** Implementar motor dos 26 avisos e relatórios (`D4`): eventos de inicialização/desligamento/reinício/suspensão/retorno/falha inesperada, carregador/bateria/saúde, temperatura/CPU/RAM/SSD/app excessivo, rede/Wi-Fi/retorno de offline, app fechado/sem resposta/confirmação de abertura e relatórios diário, semanal e resumo ao desligar (`D4`, `D11`).
- [ ] **N7.5** Implementar analítico histórico (`D8`): watts instantâneos e média horária, consumo diário/semanal/mensal, custo estimado em reais, comparativo entre perfis e períodos (hoje, ontem, 7 dias), ranking por aplicativo, autonomia estimada, saúde/desgaste/ciclos/velocidade da bateria e proteção Samsung quando acessível, separando `Medido` de `Estimado` (`D8`).
- [ ] **N7.6** Implementar renderizador local de gráficos em imagem (energia, descarga, temperaturas, CPU, GPU, RAM) para envio no Telegram e exportadores **PDF** e **CSV** sem chamadas a serviços externos (`D8`, `D21`).
- [ ] **N7.7** Criar testes xUnit com banco SQLite temporário por teste validando: retenção exata de 90 dias vs. resumos permanentes, disparo e cooldown dos 26 tipos de aviso em cenários simulados, cálculos de custo/comparativos e geração válida de arquivos PNG/PDF/CSV sem dados reais (`D4`, `D8`, `D9`).

## Aceite (CP7)
- Suíte xUnit valida em SQLite isolado: expurgo de registros com `> 90 dias` mantendo resumos diários/mensais íntegros (`D9`), emissão simulada de todas as 26 categorias de `D4` e geração não vazia de gráficos, CSV e PDF (`D8`).
- Avisos relacionados a desligamento inesperado e indisponibilidade de rede deixam explícita a limitação física de detecção sem observador externo (`D4`, `D16`).
- Zero dados reais de máquina ou envio externo ocorrem nos testes; todo banco temporário é limpo ao final.
