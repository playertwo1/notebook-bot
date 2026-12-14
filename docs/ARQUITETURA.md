# Arquitetura — Notebook Bot

**Estado:** especificação arquitetural ativa (13/12/2026). As fases **[N0 — Fundação](roadmap/windows/N0-FUNDACAO.md)** (`10/10`), **[N1 — Serviço, Bandeja e IPC](roadmap/windows/N1-SERVICO-BANDEJA-IPC.md)** (`45/45`), **[N2 — Vínculo e Telegram](roadmap/windows/N2-VINCULO-TELEGRAM.md)** (`67/67`), **[N3 — Sensores](roadmap/windows/N3-SENSORES.md)** (`89/89`) e **[N4 — Energia, Tampa e Perfis](roadmap/windows/N4-ENERGIA-TAMPA-PERFIS.md)** (CP4 aprovado no escopo automatizado, `119/119` testes em `TestResults/CP4-recuperacao.trx`, validação física pendente) foram concluídas no escopo automatizado, sem Telegram real, instalação SCM do serviço Windows, abertura de UI WPF real ou validações físicas no hardware neste host; **[N5 — Aplicativos e Agentes](roadmap/windows/N5-APPS-AGENTES.md)** foi **concluída no escopo automatizado em 13/12/2026 (CP5 aprovado após auditoria, `178/178` em `TestResults/CP5-correcoes.trx`)**; **[N6 — Automações](roadmap/windows/N6-AUTOMACOES.md)** foi **concluída no escopo automatizado (CP6 aprovado após auditoria, `254/254` em `TestResults/CP6-correcoes.trx`)**; **[N7 — Histórico, Alertas e Relatórios](roadmap/windows/N7-HISTORICO-ALERTAS-RELATORIOS.md)** foi **concluída no escopo automatizado (CP7 aprovado após auditoria, `426/426` em `TestResults/CP7-final-1.trx`)**; **[N8 — Interface Windows e Telegram](roadmap/windows/N8-UI-WINDOWS-TELEGRAM.md)** foi **concluída no escopo automatizado em 14/12/2026 (CP8 aprovado após auditoria, `511/511` em `TestResults/CP8-final-1.trx`)**, com bandeja WPF e Telegram reais ainda pendentes de validação física.

**Fonte de verdade de requisitos:** [Questionário 2026-12-13](questionario/2026-12-13-notebook-bot.md) (`D1–D26`) · **Referências visuais:** [Galeria de 40 telas](referencias/telas/index.html) (**D26**).

---

## 1. Visão geral e limites de escopo

O **Notebook Bot** (**D23**) é uma solução Windows local acompanhada e operada remotamente por conversa privada no Telegram em português brasileiro (**D16**, **D18**). O alvo de hardware de referência é um notebook **Samsung Galaxy Book6 Pro** com espera conectada S0 e plano de energia com tampa configurada para "Nada a fazer" quando em modo de trabalho contínuo.

### Exclusões explícitas
- **Sem `/ligar` e sem Wake-on-LAN (`D17`):** `D2` e `D15` foram **invalidadas**. `D1` e `D14` permanecem válidas apenas quanto às funções restantes e ao controle exclusivamente pelo celular via Telegram.
- **Sem hardware ou servidor auxiliar (`D14`, `D16`):** proibido depender de ESP32, PC secundário, servidor externo próprio, automação no roteador ou aplicativo auxiliar Android.
- **Sem telemetria externa (`D21`):** banco 100% local e nenhuma coleta externa além da API oficial do Telegram e integrações locais explicitamente autorizadas (ex.: OpenUsage/agentes locais).

---

## 2. Topologia de processos e divisão de responsabilidades (`D13`)

O Windows isola o **Serviço do Windows (Sessão 0)** da **Sessão Interativa do Usuário**. Por isso, a arquitetura separa explicitamente o núcleo persistente do agente de sessão:

```
+-------------------------------------------------------------------+
| Telegram (Celular do proprietário · D10, D14, D16, D18)          |
+---------------------------------+---------------------------------+
                                  | HTTPS (Long Polling · Bot API)
                                  v
+-------------------------------------------------------------------+
| NotebookBot.Service (Windows Service · Sessão 0 · D13)          |
| - Sobe automático antes do login; ativo com sessão bloqueada      |
| - Recuperação automática após falha                               |
| - Gateway Telegram + allowlist ID único (D10) + regra >60s (D20)  |
| - Coleta de sensores/sistema/rede + motor de alertas (D3, D4, D8) |
| - SQLite local e retenção 90d/permanente (D9)                     |
| - Agendador protegido e perfis (D6, D7, D11, D12)                 |
| - Servidor IPC local seguro (Named Pipe + ACL/SID)                |
+---------------------------------+---------------------------------+
                                  | Named Pipe local autenticado (N1)
                                  v
+-------------------------------------------------------------------+
| NotebookBot.Tray (WPF · Sessão do Usuário · D13, D19, D24, D26)   |
| - Inicia no login do usuário                                      |
| - Ícone na bandeja com estado + painel compacto estilo OpenUsage  |
| - Janela completa Windows 11 (AMOLED / Escuro / Claro) sob demanda|
| - Ações dependentes da sessão: apagar tela sem bloquear (D1, D6), |
|   brilho de monitor/WMI quando aplicável, abrir/inspecionar apps  |
|   interativos (D5) e assistente local de vínculo/configuração     |
+-------------------------------------------------------------------+
```

### Estrutura lógica planejada em `.NET 10` (C# Windows)
1. **`NotebookBot.Core`** (`net10.0` / `net10.0-windows`): modelos de domínio, regras puras (expiração `D20`, retenção `D9`, políticas `D12`, perfis `D7`, catálogo autorizado `D5`, formatação de painéis `D3`/`D18`), contratos de IPC e interfaces de infraestrutura (`IRelogio`, `ITransporteTelegram`, `ISensoresSistema`, `IControleEnergia`, `IControleTela`, `IGerenciadorProcessos`, `IRepositorioHistorico`).
2. **`NotebookBot.Service`** (`net10.0-windows`, Worker Service / `UseWindowsService`): hospedeiro em segundo plano com ciclo de vida de serviço Windows, cliente Telegram, persistência SQLite, coletor periódico, motor de alertas e servidor IPC.
3. **`NotebookBot.Tray`** (`net10.0-windows`, WPF): aplicativo de bandeja e dashboard completo fiel às 40 pranchas aprovadas (**D24**, **D26**), cliente IPC e executor de ações que exigem sessão interativa de área de trabalho.
4. **`NotebookBot.Tests`** (`net10.0-windows`, xUnit): suíte isolada com dublês/simulações (relógio falso, canal Telegram em memória, IPC em memória/pipe isolado, provedores falsos de sensores e energia sem executar comandos reais no host).
5. **Empacotamento/Instalador (`N9`, `D21`):** instalador Windows `.exe` independente, atualização com confirmação e rollback, desinstalador com opção de manter dados.

---

## 3. Segurança, privacidade e confiabilidade (`D10`, `D20`, `D21`)

| Controle | Regra arquitetural | Decisão |
|---|---|---|
| **Identidade do operador** | Aceitar apenas o `UserId` numérico do proprietário em chat privado; ignorar grupos/terceiros, registrar e alertar tentativas não autorizadas | **D10** |
| **Vínculo inicial seguro** | Proibido auto-vincular o primeiro usuário que mandar `/start`; o vínculo nasce por código/fluxo local confirmado na interface Windows | **D10**, **D21** |
| **Proteção de segredos** | Token do bot cifrado via Windows DPAPI; nunca gravar token em texto puro, logs ou pacote de diagnóstico exportável | **D10**, **D21** |
| **Expiração de comandos** | Comandos de controle recebidos com atraso `> 60s` em relação ao timestamp do Telegram são descartados com aviso ao usuário; agendamentos previamente confirmados são preservados | **D20** |
| **IPC local restrito** | Named Pipe com ACL restrita ao serviço/usuário autorizado, validação de versão de contrato e timeout curto | **D13** |
| **Confirmação de ações destrutivas** | Desligar, reiniciar, hibernar, encerrar apps com tarefas ativas e atualização exigem confirmação ou contagem regressiva cancelável | **D5**, **D10**, **D11**, **D21** |
| **Tela apagada ≠ bloqueio** | Apagar a tela sem bloquear facilita retomada remota/local, mas **não protege acesso físico**; documentar e oferecer `/bloquear` explícito | **D1**, **D6** |
| **Indisponibilidade/offline** | Perda de internet ou queda abrupta impede envio imediato; avisos de queda inesperada são inferidos no retorno (sem servidor externo por `D14`/`D16`) | **D4**, **D16** |

---

## 4. Persistência, telemetria e simulações (`D8`, `D9`)

- **Banco local SQLite:** armazena medições detalhadas por **90 dias** e agrega resumos diários e mensais permanentes com expurgo irreversível das amostras vencidas (**D9**).
- **Medição vs. estimativa (`D8`):** toda métrica exibida no painel, histórico ou relatório deve distinguir explicitamente valor medido por sensor/Windows (ex.: bateria, CPU, temperatura reportada) de valor estimado (ex.: custo em reais por tarifa, autonomia restante, watts quando não reportados diretamente pela placa).
- **Regra de simulações para testes (`N0`–`N9`):** todos os testes automatizados usam dados sintéticos, provedores simulados e bancos temporários descartáveis. **Nenhuma suíte automatizada pode suspender, hibernar, desligar o computador, alterar plano real de energia do desenvolvedor ou depender de token/ID real do Telegram.**

---

## 5. Rastreabilidade completa de decisões (`D1–D26`)

| Decisão | Resumo | Situação | Fases responsáveis |
|---|---|---|---|
| **D1** | Funções principais (iniciar com Windows, status, 8 apps, energia, tela sem bloquear, tampa) — *revisada por D17* | Ativa (sem `/ligar`) | N0, N1, N3, N4, N5, N7, N8 |
| **D2** | Ligar via Wake-on-LAN (suspensão, hibernação, desligamento) | **Invalidada por D17** | N0, N4 (verificação negativa) |
| **D3** | Dois painéis (`/status` resumido com botões e `/statuscompleto`), atualização manual | Ativa | N3, N8 |
| **D4** | Todos os 26 avisos e relatórios (energia, bateria, hardware, rede, apps, diário/semanal/desligamento) | Ativa (ressalva offline) | N3, N5, N7 |
| **D5** | Todos os 22 recursos de aplicativos e agentes (T3 Code, OpenUsage, Lumen, Claude, Codex, Antigravity, Orca, Hermes Agent) | Ativa | N5, N8 |
| **D6** | Todos os 26 recursos de tela, tampa e modos (`/autonomo`, `/transporte`) | Ativa | N4, N8 |
| **D7** | Oito perfis (`/economico`, `/equilibrado`, `/desempenho`, `/modoia`, `/noturno`, `/servidor`, `/inteligente`, `/perfis`) | Ativa | N4, N6, N8 |
| **D8** | Todos os 28 recursos de monitoramento, histórico, gráficos e exportação PDF/CSV | Ativa | N3, N7, N8 |
| **D9** | Retenção: detalhes por 90 dias; resumos diários e mensais permanentes (mão única) | Ativa | N7 |
| **D10** | Acesso exclusivo do proprietário (ID numérico privado), rejeitar terceiros, DPAPI, sem auto-vínculo | Ativa | N1, N2, N9 |
| **D11** | Todas as 20 funcionalidades de desligamento/reinício inteligentes e restauração | Ativa | N4, N6 |
| **D12** | Proteção configurável por agendamento (4 opções por item) | Ativa | N6 |
| **D13** | Serviço Windows automático antes do login + aplicativo WPF na bandeja após login | Ativa | N0, N1, N8 |
| **D14** | Controle apenas pelo celular, sem ESP32/PC auxiliar/servidor/roteador — *revisada por D17* | Ativa (sem `/ligar`) | N2 |
| **D15** | Wake-on-LAN local e remoto | **Invalidada por D17** | N0, N4 (verificação negativa) |
| **D16** | Exclusivamente Telegram no celular, sem app Android auxiliar | Ativa | N2, N8 |
| **D17** | Retirada definitiva de `/ligar` e Wake-on-LAN; mantém avisos e controles locais/remotos restantes | Ativa (bloqueia D2/D15) | Todas (N0–N9) |
| **D18** | Menu tradicional + painel interativo fixado em pt-BR no Telegram, submenus e botão voltar | Ativa | N2, N8 |
| **D19** | Painel compacto estilo OpenUsage na bandeja + dashboard completo Windows 11 claro/escuro | Ativa | N0, N8 |
| **D20** | Descartar comandos de controle `> 60s` com aviso e preservar agendamentos confirmados | Ativa | N0, N2, N6 |
| **D21** | Todos os 25 recursos de instalador `.exe`, assistente, atualização 1 clique/rollback, diagnóstico, logs, backup e privacidade | Ativa | N1, N2, N9 |
| **D22** | Subagentes implementam e testam; agente principal decide, coordena e audita; repositório próprio | Ativa | Governança N0–N9 |
| **D23** | Nome oficial do produto: **Notebook Bot** | Ativa | N0, N8, N9 |
| **D24** | Estilo visual Híbrido Premium (AMOLED/escuro/claro, destaque personalizável, gráficos, cards, bandeja com estado) | Ativa | N8, N9 |
| **D25** | Codex reservado exclusivamente à coordenação e auditoria; subagentes de outros provedores | Ativa | Governança N0–N9 |
| **D26** | Aprovação visual em 13/12/2026 das 40 telas em `docs/referencias/telas/index.html` (código/validação pendentes) | Ativa | N8, N9 |

---

## 6. Pendências em aberto e validações de hardware

Itens que **devem ser decididos ou validados antes de codificar as fases correspondentes** (explicitados como subfases de decisão em `N2`–`N7`):
1. **Política padrão de agendamento** (`D12`, `Em aberto` → `N6`).
2. **Precedência entre seleção manual de perfil e `/inteligente`, gatilhos iniciais e ação padrão da tampa** (`D6`, `D7`, `Em aberto` → `N4`/`N6`).
3. **Fluxo exato de vínculo inicial do ID, rotação/substituição de token exposto e política de confirmações** (`D10`, `D21`, `Em aberto` → `N2`/`N5`).
4. **Capacidade real do hardware Galaxy Book6 Pro (`D3`–`D8`, `D11`–`D12`):** disponibilidade de sensores térmicos por componente, leitura de watts em tempo real, APIs/chaves Samsung Settings (proteção de carga da bateria), detecção de abertura/fechamento da tampa, e ativação/viabilidade de hibernação (`powercfg /a` indicou hibernação desativada).
5. **Integrações locais com apps e agentes (`D5`):** como inspecionar status/cota de T3 Code, OpenUsage, Lumen, Claude, Codex, Antigravity, Orca e Hermes Agent de forma segura e degradar graciosamente quando um app não expõe API de tarefa ativa.

---

## 7. Governança de execução (`D22`, `D25`)

- Antes de implementar fases complexas, gerar plano técnico detalhado (skill `plano`) com arquivos exatos e critérios verificáveis.
- Delegar implementação e testes a subagentes respeitando roteamento por cota (`D22`) e mantendo Codex estritamente na coordenação, revisão e auditoria (`D25`).
- Nenhum checkpoint (`CP0–CP9`) pode ser aprovado sem auditoria dos testes automatizados e evidência de conformidade com `D17` e com o isolamento de simulações.
