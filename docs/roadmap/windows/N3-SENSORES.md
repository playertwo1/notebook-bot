# N3 — Sensores e Telemetria Local

**Estado:** Não iniciada. **Checkpoint:** CP3. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Coleta confiável e desacoplada de tempo ligado, CPU, GPU, RAM, SSD, temperaturas, bateria, consumo/watts, rede/Wi-Fi e indicadores específicos do notebook quando acessíveis, diferenciando medições reais de estimativas e degradando sem falha quando um sensor estiver indisponível (`D1`, `D3`, `D4`, `D8`).

**Pré-requisito:** CP2 aprovado (`N2` concluída).

## Subfases
- [ ] **N3.1** **Validar e decidir mapa de sensores no alvo:** catalogar no Galaxy Book6 Pro quais leituras existem nativamente (WMI/ACPI/PDH/bateria/rede) vs. sensores de temperatura/watts/proteção Samsung Settings, definindo estratégia de fallback e marcação `Medido` vs `Estimado` (`D3`, `D8`, `Em aberto`).
- [ ] **N3.2** Definir no `Core` o snapshot unificado de telemetria (`SnapshotSistema`) contemplando CPU, GPU, RAM, espaço/saúde SSD, temperaturas, bateria (nível, ciclos, desgaste, capacidade original/atual, carga/descarga, tempo restante), watts, rede/Wi-Fi, tempo ligado e top consumidores de RAM (`D1`, `D3`, `D8`).
- [ ] **N3.3** Implementar coletores Windows isolados por interface (`IColetorDesempenho`, `IColetorBateria`, `IColetorTermico`, `IColetorRede`, `IColetorSamsung`), com timeout por provedor e captura resiliente de exceções para nunca travar o `Service` (`D3`, `D8`).
- [ ] **N3.4** Implementar agregador no `Service` que consolida snapshots sob demanda (`/status` e `/statuscompleto`) e em janela periódica leve de baixo consumo em segundo plano (`D3`, `D19`).
- [ ] **N3.5** Implementar detectores de transição de estado para eventos brutos de hardware/rede (carregador conectado/desconectado, queda/retorno de internet, troca de Wi-Fi, limites de bateria 20%/10%/limite configurado, temperatura/CPU/RAM/SSD críticos) para consumo posterior do motor de alertas (`D4`).
- [ ] **N3.6** Criar testes xUnit com leitores simulados cobrindo: sensor ausente retornando estado degradado explícito (`indisponível`), distinção `Medido` vs `Estimado`, cálculo de desgaste/velocidade de carga e detecção de eventos de transição sem tocar hardware real (`D3`, `D4`, `D8`).

## Aceite (CP3)
- Suíte xUnit valida snapshot completo, degradação controlada para sensores indisponíveis e eventos de transição de bateria/rede/limites com 100% de aprovação usando provedores simulados.
- Todo campo exibível carrega metadado indicando se é medição direta ou estimativa (`D8`).
- Nenhuma dependência de rede externa é usada para coleta de telemetria (`D21`).
