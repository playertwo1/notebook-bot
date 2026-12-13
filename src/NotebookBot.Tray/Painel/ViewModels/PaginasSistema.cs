using NotebookBot.Core;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray.Painel.ViewModels;

/// <summary>Visão geral: cartões CPU, RAM, GPU e bateria, consumo da última hora e agentes ativos (prancha 06).</summary>
public sealed class PaginaVisaoGeralViewModel : PaginaBase
{
    public PaginaVisaoGeralViewModel(ContextoPainel contexto)
        : base(contexto, "visao-geral", "Visão geral", "Estado agora do notebook e dos agentes ativos.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        Limpar();

        var cpu = Indicador(painel, ContratoPainel.ChaveCpu);
        var temperatura = Indicador(painel, ContratoPainel.ChaveCpuTemperatura);
        var frequencia = Indicador(painel, ContratoPainel.ChaveCpuFrequencia);
        Cartoes.Add(Cartao(
            cpu,
            "CPU",
            $"{FormatarIndicador(temperatura)} · {Formatacao.Numero(frequencia?.Valor, "0.0", " GHz")}",
            Formatacao.TomPercentual(cpu?.Valor, 80, 95),
            Serie(painel, MetricaHistorico.CpuPercentual)));

        var ram = Indicador(painel, ContratoPainel.ChaveRam);
        var usada = Indicador(painel, ContratoPainel.ChaveRamUsadaGb);
        var total = Indicador(painel, ContratoPainel.ChaveRamTotalGb);
        Cartoes.Add(Cartao(
            ram,
            "RAM",
            $"{Formatacao.Numero(usada?.Valor, "0.0")} / {Formatacao.Numero(total?.Valor, "0.0", " GB")}",
            Formatacao.TomPercentual(ram?.Valor, 85, 95),
            Serie(painel, MetricaHistorico.RamPercentual)));

        var gpu = Indicador(painel, ContratoPainel.ChaveGpu);
        var temperaturaGpu = Indicador(painel, ContratoPainel.ChaveGpuTemperatura);
        Cartoes.Add(Cartao(
            gpu,
            "GPU",
            $"{FormatarIndicador(temperaturaGpu)} · integrada",
            Tons.Neutro,
            Serie(painel, MetricaHistorico.GpuPercentual)));

        var bateria = Indicador(painel, ContratoPainel.ChaveBateria);
        var minutosAutonomia = Indicador(painel, ContratoPainel.ChaveAutonomia)?.Valor;
        Cartoes.Add(Cartao(
            bateria,
            "Bateria",
            minutosAutonomia is null ? "Autonomia indisponível" : $"{Formatacao.Minutos(minutosAutonomia)} de autonomia",
            Formatacao.TomBateria(bateria?.Valor),
            Serie(painel, MetricaHistorico.BateriaPercentual)));

        var consumo = painel.SeriesUltimaHora.FirstOrDefault(s => s.Metrica == MetricaHistorico.PotenciaWatts);
        if (consumo is not null)
        {
            Graficos.Add(GraficoDe(consumo, Tons.Destaque) with
            {
                Titulo = $"Consumo de energia · {Formatacao.Numero(Indicador(painel, ContratoPainel.ChavePotencia)?.Valor, "0.0", " W")} agora"
            });
        }

        foreach (var agente in painel.Agentes)
        {
            Linhas.Add(new LinhaPagina(agente.NomePtBr, agente.CotaPtBr ?? "Sem cota informada", agente.EstadoPtBr, Tons.Roxo, null, null));
        }

        if (painel.ContagemEmAndamento is not null)
        {
            Faixas.Add(FaixaContagem(painel.ContagemEmAndamento, ComandoAcao("Cancelar", AcaoPainel.CancelarContagem)));
        }
    }
}

/// <summary>Monitoramento: todos os indicadores com rótulo Medido, Estimado ou Indisponível, e as séries da última hora.</summary>
public sealed class PaginaMonitoramentoViewModel : PaginaBase
{
    public PaginaMonitoramentoViewModel(ContextoPainel contexto)
        : base(contexto, "monitoramento", "Monitoramento", "Todos os indicadores locais. Indisponível aparece como —.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        Limpar();

        foreach (var indicador in painel.Indicadores)
        {
            Cartoes.Add(new CartaoPagina(
                indicador.NomePtBr,
                FormatarIndicador(indicador),
                Formatacao.Origem(indicador.Origem),
                Formatacao.Dica(indicador),
                Tons.Neutro,
                Array.Empty<double?>()));
        }

        foreach (var serie in painel.SeriesUltimaHora)
        {
            Graficos.Add(GraficoDe(serie, Tons.Destaque));
        }
    }
}

/// <summary>Energia e bateria: potência, consumo, saúde e ações de energia com confirmação local (prancha 09 e 10).</summary>
public sealed class PaginaEnergiaViewModel : PaginaBase
{
    public PaginaEnergiaViewModel(ContextoPainel contexto)
        : base(contexto, "energia", "Energia e bateria", "Potência, consumo, saúde da bateria e ações de energia.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        Limpar();

        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChavePotencia), "Potência agora", $"Perfil {painel.PerfilAtivoPtBr}", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveConsumoHojeKwh), "Consumo hoje", "Medição do serviço", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveCustoHoje), "Custo estimado hoje", "Tarifa configurada", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveBateriaSaude), "Saúde da bateria", "Capacidade estimada", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveBateriaCiclos), "Ciclos de carga", "Desde a instalação", Tons.Neutro));
        Cartoes.Add(Cartao(Indicador(painel, ContratoPainel.ChaveAutonomia), "Autonomia", "No perfil atual", Tons.Neutro));

        var potencia = painel.SeriesUltimaHora.FirstOrDefault(s => s.Metrica == MetricaHistorico.PotenciaWatts);
        if (potencia is not null)
        {
            Graficos.Add(GraficoDe(potencia, Tons.Destaque));
        }

        Acoes.Add(ComandoConfirmado("Desligar", AcaoPainel.IniciarDesligamento, "Desligar o notebook",
            "O notebook será desligado após a contagem de 30 s, que pode ser cancelada. Confirmar?"));
        Acoes.Add(ComandoConfirmado("Reiniciar", AcaoPainel.IniciarReinicio, "Reiniciar o notebook",
            "O notebook será reiniciado após a contagem de 30 s. Aplicativos abertos podem perder trabalho não salvo. Confirmar?"));
        Acoes.Add(ComandoConfirmado("Hibernar", AcaoPainel.IniciarHibernacao, "Hibernar o notebook",
            "O notebook entrará em hibernação após a contagem de 30 s. Confirmar?", perigo: false));
        Acoes.Add(ComandoConfirmado("Suspender", AcaoPainel.IniciarSuspensao, "Suspender o notebook",
            "O notebook será suspenso após a contagem de 30 s. Confirmar?", perigo: false));

        if (painel.ContagemEmAndamento is not null)
        {
            Faixas.Add(FaixaContagem(painel.ContagemEmAndamento, ComandoAcao("Cancelar", AcaoPainel.CancelarContagem)));
        }
    }
}

/// <summary>Aplicativos e agentes: favoritos autorizados, abrir e fechar (fechar exige confirmação local).</summary>
public sealed class PaginaAplicativosViewModel : PaginaBase
{
    public PaginaAplicativosViewModel(ContextoPainel contexto)
        : base(contexto, "aplicativos", "Aplicativos e agentes", "Somente os aplicativos autorizados e os agentes ativos.")
    {
    }

    public override void Atualizar(PainelServicoIpc painel)
    {
        Limpar();

        foreach (var app in painel.Aplicativos)
        {
            var emExecucao = app.EstadoPtBr == "Em execução";
            Linhas.Add(new LinhaPagina(
                app.NomePtBr,
                app.Favorito ? "Favorito" : "Autorizado",
                app.EstadoPtBr,
                emExecucao ? Tons.Destaque : Tons.Neutro,
                app.PodeAbrir ? ComandoAcao("Abrir", AcaoPainel.AbrirAplicativo, app.Id) : null,
                app.PodeFechar
                    ? ComandoConfirmado("Fechar", AcaoPainel.FecharAplicativo, "Fechar aplicativo",
                        $"Fechar {app.NomePtBr}? Trabalho não salvo pode ser perdido. Confirmar?", app.Id)
                    : null));
        }

        foreach (var agente in painel.Agentes)
        {
            Linhas.Add(new LinhaPagina(agente.NomePtBr, agente.CotaPtBr ?? "Sem cota informada", agente.EstadoPtBr, Tons.Roxo, null, null));
        }

        Faixas.Add(new FaixaPagina("Apps com tarefas ativas pedem confirmação antes de fechar.", Tons.Azul, null));
    }
}
