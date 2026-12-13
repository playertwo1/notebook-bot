# N0 — Fundação

**Estado:** Concluída em 13/12/2026 (CP0 aprovado). **Checkpoint:** CP0. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Solução `.NET 10` em C# para Windows criada com quatro projetos isolados (`Core`, `Service` Worker, `Tray` WPF na bandeja e `Tests` xUnit), build `Release` limpo e testes básicos da regra de expiração de comandos (`D20`), sem código de Wake-on-LAN (`D17`).

**Pré-requisito:** nenhum (fundação do projeto com decisões `D1–D26` documentadas).

## Subfases
- [x] **N0.1** Criar solução `NotebookBot.sln`, `.gitignore`, `Directory.Build.props` (`net10.0-windows`, anulabilidade estrita e avisos tratados com rigor) e estrutura de pastas `src/` e `tests/` sob a identidade **Notebook Bot** (`D22`, `D23`).
  - *Evidência:* `NotebookBot.sln`, `.gitignore` (ignorando `[Tt]est[Rr]esult*/`, `bin/`, `obj/`) e `Directory.Build.props` (`net10.0-windows`, `<Nullable>enable</Nullable>`, `<TreatWarningsAsErrors>true</TreatWarningsAsErrors>`, `<WarningLevel>9999</WarningLevel>`, `Product/Company/Authors = Notebook Bot`) organizando `src/` e `tests/`.
- [x] **N0.2** Criar projeto `NotebookBot.Core` sem dependências de UI/Windows Service, definindo contratos de relógio (`IRelogio`), identidade de comandos e o avaliador puro da regra de expiração de 60 segundos (`D20`) com preservação de agendamentos confirmados (`D13`, `D20`).
  - *Evidência:* `src/NotebookBot.Core/NotebookBot.Core.csproj` (sem `ProjectReference` nem pacotes de UI/Service) com `IRelogio.cs`, `IdentidadeProduto.cs`, `IdentidadeComando.cs`, `AgendamentoConfirmado.cs` e `AvaliadorExpiracaoComandos.cs`.
- [x] **N0.3** Criar projeto `NotebookBot.Service` (Worker Service Windows) referenciando apenas `Core`, com inicialização mínima de serviço e suporte a injeção de dependência isolada (`D13`).
  - *Evidência:* `src/NotebookBot.Service/NotebookBot.Service.csproj` (`Microsoft.NET.Sdk.Worker`, `Microsoft.Extensions.Hosting`, `Microsoft.Extensions.Hosting.WindowsServices` e referência exclusiva a `NotebookBot.Core`) com `Program.cs`, `ConfiguracaoServicoNotebookBot.cs` e `NotebookBotWorker.cs`, validados pelo teste `ServiceDI_ResolveNucleoEWorkerIsoladosSemIniciarServicoOuRede`.
- [x] **N0.4** Criar projeto `NotebookBot.Tray` (WPF bandeja) referenciando apenas `Core`, com janela/ícone mínimo de bandeja em pt-BR e sem dependência direta do projeto `Service` (`D13`, `D19`, `D23`).
  - *Evidência:* `src/NotebookBot.Tray/NotebookBot.Tray.csproj` (`WinExe`, `UseWPF=true`, referência exclusiva a `NotebookBot.Core`, sem `NotebookBot.Service`) com `App.xaml(.cs)`, `MainWindow.xaml(.cs)`, `ConfiguracaoBandejaNotebookBot.cs`, `IconeBandeja.cs` e `PainelBandejaViewModel.cs`, validados pelo teste `TrayDI_ResolveViewModelEmPtBrComIdentidadeNotebookBotSemAbrirJanelaReal`.
- [x] **N0.5** Criar projeto `NotebookBot.Tests` (xUnit) com suíte inicial de testes determinísticos para a regra `D20` (<= 60s aceito, == 60s limiar definido, > 60s descartado com aviso de expiração, agendamentos confirmados preservados e relógio simulado), além de teste estrutural garantindo ausência de referências a `/ligar` ou Wake-on-LAN (`D2`, `D15`, `D17`, `D20`).
  - *Evidência:* `tests/NotebookBot.Tests/NotebookBot.Tests.csproj` com `RelogioFalso.cs`, `AvaliadorExpiracaoComandosTests.cs` (6 testes determinísticos da regra `D20`) e `ConformidadeArquiteturalTests.cs` (4 testes cobrindo isolamento de projetos, regra `D17` e resolução DI isolada de `Service` e `Tray`).
- [x] **N0.6** Validar build completo em configuração `Release` (`dotnet build -c Release`) e execução integral de `dotnet test -c Release` com relatório auditado (`D22`, `D25`).
  - *Evidência:* `dotnet build NotebookBot.sln -c Release --no-incremental` concluído com `0 Aviso(s)` e `0 Erro(s)` nos 4 projetos; `dotnet test NotebookBot.sln -c Release --no-build --logger "trx;LogFileName=CP0.trx" --results-directory TestResults` aprovado com `10/10` testes (`Com falha: 0`, `Ignorado: 0`, duração `202 ms`) em `TestResults/CP0.trx`.

## Aceite (CP0)
- [x] `dotnet build -c Release` conclui com `0` erros e `0` warnings bloqueantes nos 4 projetos (`Core`, `Service`, `Tray`, `Tests`).
- [x] `dotnet test -c Release` passa 100% dos casos de regra `D20` (mínimo 5 cenários cobrindo válido, fronteira de 60s, expirado e preservação de agendamento) usando relógio simulado (`6` cenários em `AvaliadorExpiracaoComandosTests` + `4` em `ConformidadeArquiteturalTests`).
- [x] Verificação de dependências confirma que `Core` não referencia `Service` nem `Tray`, e `Tray` não referencia `Service`.
- [x] Nenhum código de `/ligar` ou Wake-on-LAN existe (`D17`); nenhum dado real, token real ou comando real de energia é executado nos testes.

## Evidência de aceite (CP0 — 13/12/2026)
- **Build:** `dotnet build NotebookBot.sln -c Release --no-incremental` → `Compilação com êxito. 0 Aviso(s), 0 Erro(s)` (`Core`, `Service`, `Tray`, `Tests`).
- **Testes:** `dotnet test NotebookBot.sln -c Release --no-build --logger "trx;LogFileName=CP0.trx" --results-directory TestResults` → `Aprovado! – Com falha: 0, Aprovado: 10, Ignorado: 0, Total: 10` (registrado em `TestResults/CP0.trx`).
- **Escopo operacional:** validação executada exclusivamente por build e testes isolados em `Release`, sem instalar serviços Windows e sem abrir interface gráfica real.
