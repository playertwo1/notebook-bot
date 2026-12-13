# N0 — Fundação

**Estado:** Em andamento (sem aceite CP0). **Checkpoint:** CP0. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Solução `.NET 10` em C# para Windows criada com quatro projetos isolados (`Core`, `Service` Worker, `Tray` WPF na bandeja e `Tests` xUnit), build `Release` limpo e testes básicos da regra de expiração de comandos (`D20`), sem código de Wake-on-LAN (`D17`).

**Pré-requisito:** nenhum (fundação do projeto com decisões `D1–D26` documentadas).

## Subfases
- [ ] **N0.1** Criar solução `NotebookBot.sln`, `.gitignore`, `Directory.Build.props` (`net10.0-windows`, anulabilidade estrita e avisos tratados com rigor) e estrutura de pastas `src/` e `tests/` sob a identidade **Notebook Bot** (`D22`, `D23`).
- [ ] **N0.2** Criar projeto `NotebookBot.Core` sem dependências de UI/Windows Service, definindo contratos de relógio (`IRelogio`), identidade de comandos e o avaliador puro da regra de expiração de 60 segundos (`D20`) com preservação de agendamentos confirmados (`D13`, `D20`).
- [ ] **N0.3** Criar projeto `NotebookBot.Service` (Worker Service Windows) referenciando apenas `Core`, com inicialização mínima de serviço e suporte a injeção de dependência isolada (`D13`).
- [ ] **N0.4** Criar projeto `NotebookBot.Tray` (WPF bandeja) referenciando apenas `Core`, com janela/ícone mínimo de bandeja em pt-BR e sem dependência direta do projeto `Service` (`D13`, `D19`, `D23`).
- [ ] **N0.5** Criar projeto `NotebookBot.Tests` (xUnit) com suíte inicial de testes determinísticos para a regra `D20` (<= 60s aceito, == 60s limiar definido, > 60s descartado com aviso de expiração, agendamentos confirmados preservados e relógio simulado), além de teste estrutural garantindo ausência de referências a `/ligar` ou Wake-on-LAN (`D2`, `D15`, `D17`, `D20`).
- [ ] **N0.6** Validar build completo em configuração `Release` (`dotnet build -c Release`) e execução integral de `dotnet test -c Release` com relatório auditado (`D22`, `D25`).

## Aceite (CP0)
- `dotnet build -c Release` conclui com `0` erros e `0` warnings bloqueantes nos 4 projetos (`Core`, `Service`, `Tray`, `Tests`).
- `dotnet test -c Release` passa 100% dos casos de regra `D20` (mínimo 5 cenários cobrindo válido, fronteira de 60s, expirado e preservação de agendamento) usando relógio simulado.
- Verificação de dependências confirma que `Core` não referencia `Service` nem `Tray`, e `Tray` não referencia `Service`.
- Nenhum código de `/ligar` ou Wake-on-LAN existe (`D17`); nenhum dado real, token real ou comando real de energia é executado nos testes.
