# N2 — Vínculo Local Seguro e Telegram

**Estado:** Não iniciada. **Checkpoint:** CP2. **Índice:** [WINDOWS](../WINDOWS.md).

**Resultado:** Canal privado exclusivo do proprietário no Telegram operando com token protegido por Windows DPAPI, vínculo inicial local seguro (sem auto-vínculo no primeiro contato), bloqueio/alerta de terceiros e descarte de comandos com mais de 60 segundos (`D10`, `D14`, `D16`, `D18`, `D20`).

**Pré-requisito:** CP1 aprovado (`N1` concluída).

## Subfases
- [ ] **N2.1** **Decidir pendências de vínculo e token:** fechar o formato exato do código temporário de pareamento local, o fluxo de troca/rotação de token exposto sem perder histórico e a regra de re-vínculo caso o proprietário troque de conta (`D10`, `D21`, `Em aberto`).
- [ ] **N2.2** Implementar cofre local de credenciais usando Windows DPAPI (`ProtectedData`) no `Service`/`Core`, garantindo que o token do bot nunca seja persistido em claro nem incluído em logs ou diagnósticos (`D10`, `D21`).
- [ ] **N2.3** Implementar fluxo de vínculo inicial seguro entre a UI local (via IPC) e o gateway Telegram: gerar desafio temporário de uso único, exigir confirmação na interface Windows e impedir auto-vínculo automático no primeiro `/start` (`D10`, `D21`).
- [ ] **N2.4** Implementar guarda de autorização no gateway Telegram: aceitar somente mensagens privadas do `UserId` numérico vinculado; ignorar grupos/canais e terceiros, registrar tentativa não autorizada e notificar o proprietário (`D10`, `D14`, `D16`).
- [ ] **N2.5** Integrar o avaliador `D20` no pipeline de entrada do Telegram: calcular atraso em UTC contra relógio confiável, descartar comandos de controle com `> 60s` enviando aviso em pt-BR no Telegram e manter agendamentos já confirmados intactos (`D18`, `D20`).
- [ ] **N2.6** Implementar roteador base de comandos em pt-BR e teste de conexão (sem `/ligar` por `D17`), com abstração `ITransporteTelegram` testável em memória (`D17`, `D18`, `D21`).
- [ ] **N2.7** Cobrir com testes xUnit simulados (sem token real, sem rede real): pareamento com código válido/expirado, bloqueio de terceiro + alerta ao dono, proteção DPAPI em diretório temporário e descarte `D20` no pipeline de mensagens (`D10`, `D20`, `D21`).

## Aceite (CP2)
- `100%` dos testes de segurança de acesso (`D10`), DPAPI (`D21`) e expiração (`D20`) passam usando `ITransporteTelegram` simulado e armazenamento temporário isolado.
- Zero comandos `/ligar` ou referências a servidor intermediário/app Android existem no roteador (`D14`, `D16`, `D17`).
- Nenhuma credencial real ou ID real de usuário consta em repositório, fixtures ou logs de teste.
