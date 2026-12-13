# N1 — Serviço, Bandeja e IPC Local Seguro

**Estado:** Concluída no escopo automatizado em 13/12/2026 (CP1 aceito pelo coordenador com `45/45` testes aprovados em `TestResults/CP1-revisao.trx`; checklist físico de instalação de serviço, registro e UI real permanece pendente para ambiente controlado). **Checkpoint:** CP1. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** `NotebookBot.Service` opera como Serviço do Windows automático antes do login com política de recuperação após falha, comunicando-se via IPC local seguro (Named Pipe autenticado) com `NotebookBot.Tray` iniciado no login do usuário.

**Pré-requisito:** CP0 aprovado em 13/12/2026 (`N0` concluída com build `Release` limpo e `10/10` testes aprovados em `TestResults/CP0.trx`).

## Subfases
- [x] **N1.1** Definir no `Core` os contratos versionados de mensagens IPC (`Ping`, `EstadoServico`, `ComandoSessao`, `EventoSessao`) e política de timeout/reconexão (`D13`).
  - *Evidência (CP1 aceito no escopo automatizado):* `src/NotebookBot.Core/Ipc/ProtocoloIpc.cs`, `MensagensIpc.cs`, `EnquadramentoIpc.cs`, `CanalBidirecionalIpc.cs`, `SegurancaPipeIpc.cs` e `SanitizadorLogSeguro.cs` implementam protocolo v1 com prefixo de tamanho de 4 bytes, limite configurável (padrão 64 KiB, validado antes de alocar buffer), timeouts curtos, backoff exponencial e ações de sessão estritamente tipadas (`ApagarTela`, `ReacenderTela`, `AbrirAplicativoAutorizado`, `ConsultarEstadoSessao`).
- [x] **N1.2** Configurar `NotebookBot.Service` para modo Windows Service (`UseWindowsService`), operação antes do login e com sessão bloqueada, log estruturado local sem credenciais e registro de configuração de recuperação automática após falha (`D13`, `D21`).
  - *Evidência (CP1 aceito no escopo automatizado):* `src/NotebookBot.Service/ConfiguracaoServicoNotebookBot.cs`, `NotebookBotWorker.cs`, `ConfiguracaoInstalacaoServicoWindows.cs` e `OpcoesIpcServidor.cs` configuram `UseWindowsService`, logging estruturado UTC sem credenciais e especificação declarativa (`LocalSystem`, `start= auto`, `reset= 86400`, `restart/5000/restart/15000/restart/60000`, `failureflag 1`), com falha fechada quando `SidProprietarioAutorizado` está ausente.
- [x] **N1.3** Implementar servidor Named Pipe no `Service` com ACL restrita ao sistema e ao SID do usuário proprietário autorizado, validando versão de protocolo e rejeitando conexões não autorizadas (`D10`, `D13`).
  - *Evidência (CP1 aceito no escopo automatizado):* `src/NotebookBot.Service/ServidorIpcNamedPipe.cs` + `FabricaAclPipeWindows` e `ResolvedorIdentidadePipeWindows` aplicam ACL protegida (`LocalSystem` + criador/proprietário autorizado, `Deny` explícito para `NetworkSid`, sem `Everyone`/`AuthenticatedUsers`/`Users`), verificam identidade real do SO sem confiar em SID do payload, rejeitam acesso remoto, conexão anônima, versão incompatível, quadros acima do limite e estouro de handshake.
- [x] **N1.4** Implementar cliente IPC resiliente no `NotebookBot.Tray` com reconexão automática quando o serviço reiniciar, exibição de estado conectado/desconectado na bandeja e suporte a inicialização no login do usuário (`D13`, `D19`).
  - *Evidência (CP1 aceito no escopo automatizado):* `src/NotebookBot.Tray/ClienteIpcNamedPipe.cs`, `OpcoesIpcCliente.cs`, `GerenciadorConexaoIpcBandeja.cs`, `PainelBandejaViewModel.cs`, `IconeBandeja.cs`, `MainWindow.xaml`, `App.xaml.cs` e `DefinicaoInicializacaoBandeja.cs` implementam cliente local exclusivo (`"."`), verificação do SID proprietário do pipe contra servidor impostor antes do handshake, falha fechada sem configuração, reconexão com backoff, estado de conexão na bandeja/ViewModel e especificação declarativa de logon (`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`).
- [x] **N1.5** Implementar despacho simulado de ações que dependem da sessão interativa (ex.: solicitação de apagar tela/reacender e abrir app de sessão) mantendo `Service` e `Tray` desacoplados (`D1`, `D6`, `D13`).
  - *Evidência (CP1 aceito no escopo automatizado):* `IDespachanteAcoesSessao` em `Core` desacopla `ServidorIpcNamedPipe` (`Service`) de `DespachanteAcoesSessaoSimulado` (`Tray`), executando exclusivamente ações simuladas e tipadas (`ModoSimulado = true`) sem chamadas reais de tela, energia ou `Process.Start`.
- [x] **N1.6** Criar testes xUnit de integração IPC em pipe isolado por teste (handshake, versão incompatível, reconexão após reinício simulado do servidor e rejeição de cliente não autorizado), sem alterar serviços reais do sistema operacional no teste automatizado (`D13`).
  - *Evidência (CP1 aceito no escopo automatizado):* `tests/NotebookBot.Tests/ProtocoloIpcContratosTests.cs` e `tests/NotebookBot.Tests/IpcIntegracaoSegurancaTests.cs` com 35 novos testes além dos 10 de N0 (`39/39` originais em `TestResults/CP1.trx`; `45/45` após correção de auditoria N1 em `TestResults/CP1-revisao.trx`).

## Aceite (CP1)
- [x] Testes xUnit de IPC passam 100% em `Release` cobrindo comunicação bidirecional, timeout e reconexão simulada sem depender do Service Control Manager do host.
- [ ] Checklist de verificação manual em ambiente controlado (quando aplicável ao aceite de serviço) documenta configuração de início automático e recuperação após falha sem privilégios excessivos. *(Pendente de execução física em ambiente controlado; especificação documentada abaixo.)*
- [x] Nenhum segredo em texto puro nem telemetria externa existe em logs ou mensagens IPC (`D21`).

## Evidências automatizadas e separação real vs. simulado (pré-auditoria CP1)
- **Build `Release`:** `dotnet build NotebookBot.sln -c Release --no-incremental` → `Compilação com êxito. 0 Aviso(s), 0 Erro(s)` nos 4 projetos (`Core`, `Service`, `Tray`, `Tests`).
- **Suíte xUnit `Release` (linha de base):** `dotnet test NotebookBot.sln -c Release --no-build --logger "trx;LogFileName=CP1.trx" --results-directory TestResults` → `Aprovado! – Com falha: 0, Aprovado: 39, Ignorado: 0, Total: 39, Duração: 880 ms` (`TestResults/CP1.trx`).
- **Suíte xUnit `Release` (revisão pós-achado de auditoria N1):**
  - *Correções aplicadas:*
    - `src/NotebookBot.Core/Ipc/EnquadramentoIpc.cs`: `DesserializarPayload<TPayload>` converte `JsonException` e payloads `Undefined`/`Null` em `InvalidDataException`; `LerEnvelopeAsync` rejeita envelopes sem propriedade `payload`.
    - `src/NotebookBot.Core/Ipc/CanalBidirecionalIpc.cs`: `DisposeAsync` executa descarte determinístico de `_ctsInterno` e `_semaforoEscrita` em `finally`, classifica erros esperados de encerramento (`OperationCanceledException`, `IOException`, `InvalidDataException`, `TimeoutException`, `ObjectDisposedException`) sem engolir falhas inesperadas e protege liberação do semáforo contra descarte concorrente em `EnviarAsync`.
    - `src/NotebookBot.Service/ServidorIpcNamedPipe.cs`: `finally` aninhado em `AtenderClienteAsync` e `ExecutarAsync` garante descarte de `NamedPipeServerStream` mesmo diante de falhas no canal/sessão, e `WaitAsync` do semáforo de instâncias trata cancelamento normal no encerramento.
    - `src/NotebookBot.Tray/ClienteIpcNamedPipe.cs` e `src/NotebookBot.Tray/GerenciadorConexaoIpcBandeja.cs`: `DisposeAsync` e `ConectarAsync` garantem descarte determinístico do `NamedPipeClientStream` em `finally`; `ErroProtocolo` é classificado como `VersaoProtocoloIncompativelIpcException` (`versao_incompativel`) ou `InvalidDataException`; `GerenciadorConexaoIpcBandeja` restringe reconexão automática a `IOException`, `TimeoutException` e `InvalidDataException`, propagando falhas inesperadas (ex.: `InvalidOperationException` de despachante) após liberar o pipe.
  - *Regressão antes/depois (dados sintéticos em pipes isolados):*
    - Antes das correções: os 5 novos testes de regressão falharam reproduzindo relançamento de `InvalidDataException` em `DisposeAsync`, escape de `JsonException` em payload malformado, vazamento de instância de pipe (`Todas as instâncias de pipes estão ocupadas`), interrupção da reconexão após quadro inválido pós-handshake e engolimento de `InvalidOperationException` inesperada (`40/45` aprovados, `5` falhas).
    - Depois das correções: `dotnet build NotebookBot.sln -c Release --no-incremental` → `0 Aviso(s), 0 Erro(s)`; `dotnet test NotebookBot.sln -c Release --no-build --logger "trx;LogFileName=CP1-revisao.trx" --results-directory TestResults` → `Aprovado! – Com falha: 0, Aprovado: 45, Ignorado: 0, Total: 45, Duração: 2 s` (`TestResults/CP1-revisao.trx`), cobrindo quadro inválido pós-handshake, payload malformado/ausente, descarte sem vazamento em pipe com `NumeroMaximoInstanciasPipe = 1`, reconexão automática funcional e propagação de falha inesperada.
- **Limitações mantidas (CP1 segue pendente de aprovação):**
  - Testes de regressão de quadro/payload inválidos e reconexão utilizam quadros sintéticos, `DespachanteAcoesSessaoSimulado` e servidor sintético em pipes isolados por GUID na conta local atual; não validam segundo usuário/sessão `LocalSystem`, SCM, instalação real do serviço, registro (`HKCU\...\Run`), UI real, bloqueio de energia/tela ou Telegram.
  - Em `ClienteEBandeja_QuadroInvalidoEPayloadInvalidoPosHandshake_DescartaPipeEReconectaSemVazamento`, o envio de `ComandoSessao` pelo servidor ocorre após a sinalização de `EstadoConexaoIpcBandeja.Conectado` na bandeja (seguindo o padrão de `ReconexaoAutomatica_AposReinicioSimuladoDoServidor_BandejaReconectaERecebeNovoComando`).
- **Verificações reais executadas (sem alterar host/SCM/registro):**
  - Isolamento de projetos e ausência de `/ligar` ou Wake-on-LAN (`D17`) em `ConformidadeArquiteturalTests`.
  - Pipes Windows reais isolados por GUID (`NamedPipeServerStreamAcl.Create` + `NamedPipeClientStream`), ACL real do kernel (`GetAccessControl()` confirmando `Deny NetworkSid`, `Allow LocalSystem` + usuário proprietário e ausência de `Everyone`/`AuthenticatedUsers`), resolução real de `WindowsIdentity`, rejeição real de `TokenImpersonationLevel.Anonymous`, handshake real, `Ping`/`Pong`, `EstadoServico`, troca bidirecional `ComandoSessao`/`EventoSessao`, rejeição de versão incompatível, rejeição de quadro acima do limite, timeout de handshake, cancelamento em voo e falha fechada sem SID configurado.
  - Verificação de logs em memória confirmando ausência de tokens, credenciais e SID completo em texto puro.
- **Verificações simuladas / identidades sintéticas:**
  - Rejeição de cliente não autorizado (incluindo payload JSON com SID forjado), rejeição de acesso remoto (`EhAcessoRemoto = true`) e rejeição de servidor impostor validados com `IResolvedorIdentidadePipe` sintético (pois a suíte executa sob uma única conta local sem segundo usuário/sessão `LocalSystem`).
  - Execução de ações da sessão (`ApagarTela`, `ReacenderTela`, `AbrirAplicativoAutorizado`, `ConsultarEstadoSessao`) estritamente simulada em memória (`DespachanteAcoesSessaoSimulado`).
  - Reinício do servidor simulado pelo encerramento e recriação da instância `ServidorIpcNamedPipe` no mesmo pipe isolado para validar reconexão automática da bandeja.

## Checklist de verificação manual em ambiente controlado (não executado neste host)
> **Nota:** Nenhuma etapa abaixo foi executada automaticamente neste ambiente, preservando SCM, Registro, contas, energia e inicialização do host.

1. **Instalação do serviço (gerado por `ConfiguracaoInstalacaoServicoWindows.GerarEspecificacaoComandosSc`)**:
   - Criar serviço automático pré-login como `LocalSystem`:
     - `sc.exe create "NotebookBot" binPath= "\"<caminho>\NotebookBot.Service.exe\"" start= auto obj= "LocalSystem" DisplayName= "Notebook Bot"`
     - `sc.exe description "NotebookBot" "Serviço local do Notebook Bot ativo antes do login e com sessão bloqueada, com IPC local autenticado."`
   - Configurar recuperação automática após falha (reinício em 5s, 15s e 60s; reset diário; falhas com código de saída diferente de zero):
     - `sc.exe failure "NotebookBot" reset= 86400 actions= restart/5000/restart/15000/restart/60000`
     - `sc.exe failureflag "NotebookBot" 1`
2. **Validação de operação pré-login e sessão bloqueada**:
   - Reiniciar máquina controlada e confirmar antes do login (`sc.exe query NotebookBot` ou sessão SSH/remota administrativa) que `STATE` é `RUNNING` na Sessão 0 e que não há abertura de pipe sem `SidProprietarioAutorizado` configurado (falha fechada).
   - Configurar `SidProprietarioAutorizado` da conta do proprietário no serviço e `SidServidorEsperado = S-1-5-18` (`LocalSystem`) na bandeja.
   - Bloquear a sessão (`Win+L`), verificar nos logs locais estruturados ausência de credenciais/tokens e continuidade do serviço.
3. **Validação de inicialização da bandeja no login e ACL do pipe**:
   - Registrar inicialização no login do usuário apenas em ambiente controlado conforme `DefinicaoInicializacaoBandeja`: chave `HKCU\Software\Microsoft\Windows\CurrentVersion\Run`, valor `NotebookBotTray`, comando `"<caminho>\NotebookBot.Tray.exe" --bandeja`.
   - Efetuar logon com o usuário proprietário autorizado, confirmar ícone da bandeja conectado e inspecionar ACL do pipe (`[System.IO.Pipes.PipesAclExtensions]` / `accesschk`) confirmando apenas `NT AUTHORITY\SYSTEM`, SID do proprietário autorizado e negação explícita de `NT AUTHORITY\NETWORK`.
   - Testar conexão com segunda conta local não autorizada e confirmar rejeição pela ACL/SO.
4. **Validação da política de recuperação**:
   - Em ambiente controlado, finalizar `NotebookBot.Service.exe` de forma abrupta e confirmar reinício automático após ~5s e reconexão automática de `NotebookBot.Tray`.
5. **Limpeza após validação manual**:
   - `sc.exe stop "NotebookBot"` e `sc.exe delete "NotebookBot"`; remover entrada de teste em `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` (`NotebookBotTray`).
