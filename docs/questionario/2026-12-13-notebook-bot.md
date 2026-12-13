# Notebook Bot
Fora de escopo: ligar ou despertar remotamente o notebook, inclusive via Wake-on-LAN (D17).
Status: em andamento · Início: 2026-12-13 · Sessões: 2026-12-13
Objetivo: controlar e acompanhar o notebook pessoal pelo Telegram.
Por quê: usar as funções do PC Casa longe do notebook e manter o trabalho ativo com a tela apagada.
Combinado: uma pergunta por vez.

## Contexto
- Imagem do PC Casa enviada pelo usuário como referência de menu.
- Samsung Galaxy Book6 Pro, espera S0 conectada e Wi-Fi habilitado para despertar segundo Win32_ComputerSystem e powercfg /a e /devicequery wake_armed.
- Plano Segundo Plano com ação Nada a fazer na tomada e bateria segundo powercfg /qh SCHEME_CURRENT SUB_BUTTONS LIDACTION.

## Decisões
### D1 - Funções desejadas
- Status: revisada por D17 apenas quanto a ligar o notebook.
- Pergunta: o que deseja fazer pelo Telegram longe do notebook?
- Decisão: iniciar automaticamente com o Windows, avisar ao ligar e desligar, ligar, desligar e reiniciar. Consultar tempo ligado, CPU, GPU, HD, temperatura, bateria, consumo, modo eficiente e economia de energia. Abrir T3 Code, OpenUsage, Lumen, Claude, Codex, Antigravity, Orca e Hermes Agent. Apagar a tela sem bloquear e permitir fechar a tampa mantendo o computador funcionando com a tela apagada.
- Por quê: acompanhar e controlar o notebook à distância sem interromper os aplicativos.
- Descartado: bloquear a sessão ao executar o comando de apagar a tela.

### D2 - Ligar pelo Telegram via Wake-on-LAN
- Status: invalidada por D17.
- Pergunta: em quais estados o comando /ligar deve funcionar?
- Decisão: enviar /ligar pelo Telegram no celular e usar Wake-on-LAN para suspensão, hibernação e desligamento completo.
- Por quê: controlar os três estados pelo mesmo comando.
- Descartado: limitar o objetivo à suspensão.
- Ressalva: hibernação desativada segundo powercfg /a. Nenhum estado validado fisicamente.

### D3 - Dois painéis de status
- Pergunta: como prefere o painel?
- Decisão: opção 3, /status resumido com botões de detalhes e /statuscompleto detalhado com sistema, desempenho, temperaturas, bateria, energia, rede, maiores consumidores de RAM e estado dos oito aplicativos de D1. Atualização manual.
- Por quê: consultar o essencial e acessar detalhes sob demanda.
- Descartado: painel único e atualização periódica ao vivo.
- Ressalva: os valores do exemplo eram ilustrativos. Validar disponibilidade dos sensores e indicadores Samsung.

### D4 - Todos os 26 avisos e relatórios
- Pergunta: quais notificações deseja receber?
- Decisão: todos os itens abaixo.
  - 1–6. Ligado com horário e informações iniciais, desligando com tempo ligado, reinício, suspensão ou hibernação, retorno, desligamento inesperado ou travamento detectado.
  - 7–12. Conexão e desconexão do carregador, bateria baixa (20%), crítica (10%), carga no limite configurado, consumo anormal e degradação da saúde.
  - 13–17. Temperatura alta, CPU acima de 90% por tempo prolongado, RAM acima de 90%, pouco espaço no SSD e consumo excessivo por aplicativo.
  - 18–20. Queda e retorno da internet, troca de Wi-Fi e notebook offline inesperadamente.
  - 21–23. Aplicativo monitorado fechado inesperadamente ou sem resposta e confirmação de abertura solicitada pelo Telegram.
  - 24–26. Relatório diário de uso, semanal de desempenho e consumo e resumo ao desligar com consumo, temperaturas máximas e aplicativos mais usados.
- Por quê: acompanhar o notebook à distância.
- Descartado: nenhuma categoria.
- Ressalva: perda de contato não comprova desligamento. Avisos durante indisponibilidade dependem de observador externo com internet.

### D5 - Todos os 22 recursos de aplicativos
- Pergunta: quais funcionalidades de gerenciamento de aplicativos incluir?
- Decisão: todos os itens abaixo.
  - 1–6. Abrir, fechar e reiniciar favoritos, listar programas abertos, consultar CPU, GPU e RAM individuais quando disponíveis e editar favoritos no Telegram entre aplicativos previamente autorizados.
  - 7–12. Abrir ou fechar todos os favoritos, criar grupos, iniciar selecionados com o Windows, reabrir após travamento ou saída inesperada e agendar abertura e fechamento.
  - 13–18. Ver agentes em execução, consumo por agente, alertas de falta de resposta, cotas via OpenUsage, tarefas em execução, concluídas ou aguardando intervenção e avisos de atenção conforme integrações disponíveis.
  - 19–22. Confirmar antes de fechar aplicativos, alertar sobre trabalhos em andamento antes de desligar ou reiniciar, evitar fechamento automático com tarefas ativas e restaurar o grupo após reiniciar o Windows.
- Por quê: gerenciar aplicativos e acompanhar agentes à distância preservando o trabalho.
- Descartado: nenhum dos 22 itens.
- Ressalva: validar integrações e definir como tratar fechamento agendado com confirmação pendente.

### D6 - Todos os 26 recursos de tela, tampa e modos
- Pergunta: quais recursos de tela e tampa incluir?
- Decisão: todos os 26.
  - 1–7. Apagar a tela sem bloquear, reacender remotamente, ajustar brilho de 0% a 100%, bloquear voluntariamente, consultar estado da tela, ajustar tempo para apagar e impedir suspensão automática durante tarefas.
  - 8–13. Escolher entre continuar funcionando, suspender ou hibernar ao fechar a tampa. Separar tomada e bateria, consultar posição e avisar ao abrir ou fechar conforme suporte do hardware.
  - 14–22. /autonomo mantém agentes, aplicativos e rede ativos, apaga a tela, monitora temperaturas com tampa fechada, avisa ao desconectar o carregador, hiberna em nível crítico configurável, restaura configurações anteriores ao sair e aceita duração como /autonomo 4h.
  - 23–26. /transporte restaura suspensão ou hibernação ao fechar a tampa e desativa temporariamente o modo autônomo. Avisar ao fechar a tampa na bateria com modo autônomo ativo.
- Por quê: manter o trabalho com a tela apagada e permitir preparar o notebook para transporte.
- Descartado: nenhum recurso.
- Ressalva: validar sensores e hibernação. Apagar a tela não protege a sessão contra acesso físico.

### D7 - Oito perfis de energia e desempenho
- Pergunta: quais perfis incluir?
- Decisão: todos os oito, incluindo automação inteligente.
  - /economico prioriza autonomia, economia de bateria, brilho reduzido e menos atividade em segundo plano.
  - /equilibrado restaura configurações normais e adapta consumo e desempenho à alimentação.
  - /desempenho prioriza CPU e compilações, desativa economia e monitora temperaturas.
  - /modoia prioriza os seis agentes de D1, mantém OpenUsage e Lumen ativos, evita suspensão durante tarefas, apaga a tela ociosa, monitora consumo e avisa sobre conclusões, erros e aprovações.
  - /noturno prioriza silêncio e baixo consumo, apaga a tela, mantém agentes e somente alertas críticos.
  - /servidor mantém operação contínua, tampa fechada e rede, monitora disponibilidade, recupera aplicativos autorizados e envia relatórios periódicos.
  - /inteligente alterna perfis automaticamente conforme regras configuráveis.
  - /perfis cria e edita perfis pelo Telegram com brilho, energia, aplicativos, suspensão, tampa e notificações.
- Por quê: adaptar o notebook a diferentes usos.
- Descartado: nenhum perfil.
- Ressalva: exemplos de gatilhos ainda não definidos como padrões. Validar Samsung Settings e identificação das tarefas.

### D8 - Histórico local, gráficos e relatórios
- Pergunta: incluir todos os 28 recursos de monitoramento e histórico?
- Decisão: sim, todos os 28.
  - 1–7. Watts instantâneos quando disponíveis, média horária, consumo diário, semanal e mensal, custo estimado em reais com tarifa configurável, comparação entre perfis, aplicativos que mais usam recursos e autonomia estimada.
  - 8–14. Capacidade original e atual, desgaste percentual, ciclos, histórico de degradação, velocidade de carga e descarga, tempo até completar a carga e proteção de bateria Samsung se acessível.
  - 15–21. Histórico de CPU, GPU, RAM e SSD, temperaturas mínimas, médias e máximas, tempo ligado por dia, tempo na bateria e tomada, tela ligada e apagada, tempo por aplicativo monitorado, reinicializações, desligamentos e falhas.
  - 22–28. Gráficos no Telegram de energia, descarga, temperaturas, CPU, GPU e RAM, ranking por uso de recursos, comparativo de hoje, ontem e últimos sete dias e exportação PDF e CSV.
- Por quê: acompanhar consumo e evolução do notebook.
- Descartado: nenhum item.
- Ressalva: distinguir medições de estimativas. Medição precisa do consumo total na tomada pode depender de medidor externo.

### D9 - Retenção do histórico local
- Pergunta: por quanto tempo guardar os dados?
- Decisão: opção 3, manter medições detalhadas por 90 dias e resumos diários e mensais permanentemente.
- Por quê: permitir consultas detalhadas recentes e comparações ao longo dos anos.
- Descartado: manter detalhes por 7 dias, 30 dias ou permanentemente.
- Mão única: após o descarte das medições vencidas, os resumos não permitem reconstruir as amostras individuais.
- Revisar se: for necessário consultar medições individuais com mais de 90 dias.

### D10 - Acesso exclusivo do proprietário
- Pergunta: quem poderá controlar o notebook?
- Decisão: opção 1. Aceitar apenas o ID numérico do proprietário em conversa privada. Ignorar comandos de terceiros, registrar e avisar sobre tentativas não autorizadas, confirmar ações críticas e proteger o token com recursos de segurança do Windows.
- Por quê: restringir o controle remoto ao proprietário.
- Descartado: PIN adicional e acesso multiusuário.
- Mão única: o vínculo inicial concede controle remoto. Não aceitar automaticamente o primeiro contato.
- Revisar se: houver troca ou perda de acesso à conta do proprietário.

### D11 - Desligamento e reinicialização inteligentes
- Pergunta: incluir todas as 20 funcionalidades?
- Decisão: sim, todas.
  - 1–3. Desligar e reiniciar com contagem regressiva cancelável de 30 segundos.
  - 4–7. Agendar desligamento e reinicialização por horário ou após um intervalo.
  - 8–10. Desligar, reiniciar ou hibernar quando todos os agentes terminarem.
  - 11–13. Detectar compilações e downloads em andamento e alertar sobre possíveis arquivos não salvos quando detectáveis.
  - 14–16. Enviar resumo antes de desligar, confirmar pelo Telegram o retorno do Windows após reiniciar e restaurar aplicativos selecionados.
  - 17–20. Consultar e cancelar agendamentos, suspender e hibernar remotamente.
- Por quê: controlar a energia sem perder trabalho em andamento.
- Descartado: nenhum item.
- Ressalva: informar quando não for possível confirmar o término de uma tarefa.

### D12 - Proteção configurável por agendamento
- Pergunta: como agir se o horário chegar com tarefas em andamento?
- Decisão: opção 4. Em cada agendamento, permitir aguardar a conclusão, aguardar por prazo configurável e hibernar, solicitar autorização pelo Telegram ou cancelar a ação agendada.
- Por quê: adaptar a proteção ao trabalho de cada agendamento.
- Descartado: impor uma única política a todos os agendamentos.
- Ressalva: informar estado desconhecido conforme D11. Hibernação depende da disponibilidade no Windows.

### D13 - Serviço do Windows e aplicativo na bandeja
- Pergunta: como o bot deve iniciar e ficar disponível no Windows?
- Decisão: opção 3. Serviço automático antes do login, ativo com a sessão bloqueada e com recuperação após falha. Aplicativo na bandeja iniciado após o login para configurações e interação com a área de trabalho.
- Por quê: combinar disponibilidade desde a inicialização com controle local da sessão.
- Descartado: usar somente o serviço ou somente o aplicativo de bandeja.

### D14 - Controle somente pelo celular
- Status: revisada por D17. Mantidas as restrições de dispositivos e removido /ligar.
- Pergunta: qual dispositivo auxilia o Wake-on-LAN?
- Decisão: tudo pelo celular, com /ligar pelo Telegram conforme D2. Sem ESP32, PC auxiliar, servidor externo próprio ou automação no roteador.
- Por quê: usar apenas o celular além do notebook.
- Descartado: intermediários adicionais. Aplicativo auxiliar no próprio celular ainda não confirmado.

### D15 - Wake-on-LAN local e remoto
- Status: invalidada por D17.
- Pergunta: onde usar /ligar?
- Decisão: opção 3. Na mesma rede Wi-Fi e fora de casa por 4G, 5G ou outro Wi-Fi, com seleção automática do método disponível e respeitando D14.
- Por quê: manter o mesmo comando em casa e fora.
- Descartado: limitar o objetivo a apenas uma rede.
- Ressalva: alcance remoto e despertar em cada estado ainda não comprovados.

### D16 - Somente Telegram no celular
- Pergunta: instalar aplicativo auxiliar Android?
- Decisão: opção 3. Exclusivamente Telegram no celular, sem instalar aplicativo adicional. Mantém D13 no Windows e D14.
- Por quê: controlar tudo pelo Telegram.
- Descartado: auxiliar Android discreto e aplicativo completo.
- Ressalva: não prometer alertas imediatos se o notebook perder conexão ou parar.

### D17 - Retirada da ativação remota
- Pergunta: revisão espontânea do escopo.
- Decisão: retirar /ligar e despertar remoto em qualquer estado. Manter todo o restante, inclusive aviso de inicialização, reinício, suspensão, hibernação e controle da tela.
- Por quê: usuário pediu para deixar só o restante.
- Descartado: Wake-on-LAN local e remoto e investigação de infraestrutura para esse fim.

### D18 - Menu e painel fixado do Telegram
- Pergunta: qual interface usar no Telegram?
- Decisão: opção 4. Comandos tradicionais e atalhos, painel interativo fixado na conversa privada, submenus por categoria e botão de voltar, tudo em português brasileiro. Atualizar a mesma mensagem manualmente ou em eventos relevantes, sem atualização periódica contínua (D3).
- Por quê: localizar rapidamente os controles sem procurar na conversa.
- Descartado: menu ou painel isolado e combinação sem fixação.

### D19 - Dashboard completo e modo compacto no Windows
- Pergunta: qual aparência e formato usar no aplicativo Windows?
- Decisão: opção 4. Painel compacto ao clicar na bandeja, semelhante ao OpenUsage, e janela completa sob demanda com gráficos em tempo real, componentes, aplicativos, energia, histórico, relatórios e configurações do Telegram. Visual inspirado no Windows 11 com temas claro e escuro. Baixo consumo em segundo plano como objetivo.
- Por quê: acesso rápido pela bandeja e detalhes quando necessário.
- Descartado: widget permanente na área de trabalho, interface apenas minimalista ou apenas completa.

### D20 - Expiração de comandos de controle
- Pergunta: como tratar comandos antigos recebidos após indisponibilidade?
- Decisão: opção 1. Descartar comandos de controle enviados há mais de 60 segundos, informar a expiração pelo Telegram e preservar agendamentos previamente confirmados.
- Por quê: evitar ações inesperadas após reconexão.
- Descartado: recuperar comandos vencidos para nova confirmação e aplicar políticas distintas por categoria.

### D21 - Instalação, manutenção, atualização e privacidade
- Pergunta: incluir os 25 recursos?
- Decisão: sim, todos.
  - 1–7. Instalador Windows .exe independente, assistente inicial, token pela interface, vínculo seguro da conta, teste de conexão, instalação automática do serviço e detecção dos aplicativos instalados.
  - 8–12. Verificar versões automaticamente, atualizar com um clique após confirmação, preservar configurações e histórico, listar alterações por versão e permitir retorno à versão anterior.
  - 13–21. Diagnóstico automático, recuperação de falhas, visualização e limpeza automática de logs antigos, backup e restauração das configurações, diagnóstico exportável sem credenciais, consumo do próprio bot, teste individual das integrações e desinstalação com opção de preservar dados.
  - 22–25. Credenciais protegidas pelo Windows, banco local, sem telemetria de terceiros ou coleta externa além das integrações autorizadas.
- Por quê: instalar e manter o app sem depender de terminal ou scripts manuais.
- Descartado: nenhum dos 25 itens.

### D22 - Execução e auditoria
- Pergunta: orientação direta do usuário sobre a implementação.
- Decisão: usar subagentes com roteamento por cota para implementação e testes de todo o projeto. Agente principal limitado a decisões, coordenação e auditoria. Criar repositório do projeto.
- Por quê: separar execução e auditoria.
- Descartado: implementação direta pelo agente principal.

### D23 - Nome do produto
- Pergunta: qual nome usar no aplicativo e no bot?
- Decisão: opção 1, Notebook Bot, no aplicativo Windows, instalador, identidade do ícone, notificações e bot do Telegram.
- Por quê: nome simples e direto.
- Descartado: demais nomes propostos.

### D24 - Híbrido premium
- Pergunta: qual estilo visual usar?
- Decisão: opção 4. Estrutura Windows 11, temas AMOLED, escuro e claro, cores de destaque personalizáveis, gráficos modernos, animações discretas, painel compacto inspirado no OpenUsage, componentes reorganizáveis, indicadores de saúde e desempenho por cores e ícone de bandeja com estado. Criar referências de todas as telas em projetos/notebook-bot.
- Por quê: combinar painel completo e acesso compacto.
- Descartado: restringir a identidade a apenas um tema.

### D25 - Codex reservado à coordenação e auditoria
- Pergunta: orientação direta sobre o roteamento de D22.
- Decisão: usar Codex exclusivamente como agente principal para decisões, coordenação e auditoria. Subagentes apenas de outros provedores, conforme escopo e cota.
- Por quê: reservar a cota Codex ao agente principal.
- Descartado: delegar a qualquer instância Codex.

### D26 - Aprovação visual em 13/12/2026
- Pergunta: aprovar a direção visual da galeria ou solicitar refinamentos?
- Decisão: o usuário aprovou a direção visual híbrida premium da galeria de 40 telas em docs/referencias/telas/index.html como referência para o Notebook Bot.
- Por quê: o usuário aceitou a proposta apresentada.
- Descartado: nova rodada de refinamento visual nesta etapa.
- Ressalva: aprovação visual apenas. Implementação e validação funcional ainda pendentes.

## Em aberto
- Política padrão sugerida ao criar cada agendamento.
- Precedência entre seleção manual e modo inteligente, gatilhos iniciais e comportamento padrão da tampa.
- Consumo, sensores, alertas, vínculo do ID, substituição do token exposto, confirmações e validação.
