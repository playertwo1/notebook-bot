# N1 — Serviço, Bandeja e IPC Local Seguro

**Estado:** Em andamento desde 13/12/2026 (CP1 pendente; sem implementação de N1, instalação de serviço ou UI real iniciada até o momento). **Checkpoint:** CP1. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** `NotebookBot.Service` opera como Serviço do Windows automático antes do login com política de recuperação após falha, comunicando-se via IPC local seguro (Named Pipe autenticado) com `NotebookBot.Tray` iniciado no login do usuário.

**Pré-requisito:** CP0 aprovado em 13/12/2026 (`N0` concluída com build `Release` limpo e `10/10` testes aprovados em `TestResults/CP0.trx`).

## Subfases
- [ ] **N1.1** Definir no `Core` os contratos versionados de mensagens IPC (`Ping`, `EstadoServico`, `ComandoSessao`, `EventoSessao`) e política de timeout/reconexão (`D13`).
- [ ] **N1.2** Configurar `NotebookBot.Service` para modo Windows Service (`UseWindowsService`), operação antes do login e com sessão bloqueada, log estruturado local sem credenciais e registro de configuração de recuperação automática após falha (`D13`, `D21`).
- [ ] **N1.3** Implementar servidor Named Pipe no `Service` com ACL restrita ao sistema e ao SID do usuário proprietário autorizado, validando versão de protocolo e rejeitando conexões não autorizadas (`D10`, `D13`).
- [ ] **N1.4** Implementar cliente IPC resiliente no `NotebookBot.Tray` com reconexão automática quando o serviço reiniciar, exibição de estado conectado/desconectado na bandeja e suporte a inicialização no login do usuário (`D13`, `D19`).
- [ ] **N1.5** Implementar despacho simulado de ações que dependem da sessão interativa (ex.: solicitação de apagar tela/reacender e abrir app de sessão) mantendo `Service` e `Tray` desacoplados (`D1`, `D6`, `D13`).
- [ ] **N1.6** Criar testes xUnit de integração IPC em pipe isolado por teste (handshake, versão incompatível, reconexão após reinício simulado do servidor e rejeição de cliente não autorizado), sem alterar serviços reais do sistema operacional no teste automatizado (`D13`).

## Aceite (CP1)
- Testes xUnit de IPC passam 100% em `Release` cobrindo comunicação bidirecional, timeout e reconexão simulada sem depender do Service Control Manager do host.
- Checklist de verificação manual em ambiente controlado (quando aplicável ao aceite de serviço) documenta configuração de início automático e recuperação após falha sem privilégios excessivos.
- Nenhum segredo em texto puro nem telemetria externa existe em logs ou mensagens IPC (`D21`).
