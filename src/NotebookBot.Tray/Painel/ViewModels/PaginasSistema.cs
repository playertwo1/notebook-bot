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

    public override int ColunasCartoes => 2;

    public override void Atualizar(PainelServicoIpc painel)
    {
        var cartoes = new List<CartaoPagina>(4);
        var graficos = new List<GraficoPagina>(1);
        var linhas = new List<LinhaPagina>(painel.Agentes.Count);
        var faixas = new List<FaixaPagina>(1);

        var cpu = Indicador(painel, ContratoPainel.ChaveCpu);
        var temperatura = Indicador(painel, ContratoPainel.ChaveCpuTemperatura);
        var frequencia = Indicador(painel, ContratoPainel.ChaveCpuFrequencia);
        cartoes.Add(Cartao(
            cpu,
            "CPU",
            $"{FormatarIndicador(temperatura)} · {Formatacao.Numero(frequencia?.Valor, "0.0", " GHz")}",
            Formatacao.TomPercentual(cpu?.Valor, 80, 95),
            Serie(painel, MetricaHistorico.CpuPercentual),
            Iconografia.Cpu,
            chave: "cpu"));

        var ram = Indicador(painel, ContratoPainel.ChaveRam);
        var usada = Indicador(painel, ContratoPainel.ChaveRamUsadaGb);
        var total = Indicador(painel, ContratoPainel.ChaveRamTotalGb);
        cartoes.Add(Cartao(
            ram,
            "RAM",
            $"{Formatacao.Numero(usada?.Valor, "0.0")} / {Formatacao.Numero(total?.Valor, "0.0", " GB")}",
            Formatacao.TomPercentual(ram?.Valor, 85, 95),
            Serie(painel, MetricaHistorico.RamPercentual),
            Iconografia.Ram,
            chave: "ram"));

        var gpu = Indicador(painel, ContratoPainel.ChaveGpu);
        var temperaturaGpu = Indicador(painel, ContratoPainel.ChaveGpuTemperatura);
        cartoes.Add(Cartao(
            gpu,
            "GPU",
            $"{FormatarIndicador(temperaturaGpu)} · integrada",
            Tons.Neutro,
            Serie(painel, MetricaHistorico.GpuPercentual),
            Iconografia.Gpu,
            chave: "gpu"));

        var bateria = Indicador(painel, ContratoPainel.ChaveBateria);
        var autonomia = Indicador(painel, ContratoPainel.ChaveAutonomia);
        cartoes.Add(Cartao(
            bateria,
            "Bateria",
            autonomia?.Valor is null
                ? "Autonomia indisponível"
                : $"{Formatacao.Minutos(autonomia.Valor)} de autonomia · {Formatacao.Origem(autonomia.Origem)}",
            Formatacao.TomBateria(bateria?.Valor),
            Serie(painel, MetricaHistorico.BateriaPercentual),
            Iconografia.Bateria,
            chave: "bateria"));

        var consumo = painel.SeriesUltimaHora.FirstOrDefault(s => s.Metrica == MetricaHistorico.PotenciaWatts);
        if (consumo is not null)
        {
            graficos.Add(GraficoDe(consumo, Tons.Destaque, titulo: "Consumo de energia · última hora"));
        }

        foreach (var agente in painel.Agentes)
        {
            linhas.Add(new LinhaPagina(
                agente.NomePtBr,
                agente.CotaPtBr ?? "Sem cota informada",
                agente.EstadoPtBr,
                Tons.Roxo,
                null,
                null,
                chave: $"agente:{agente.Id}"));
        }

        if (painel.ContagemEmAndamento is not null)
        {
            faixas.Add(FaixaContagem(painel.ContagemEmAndamento, ComandoAcao("Cancelar", AcaoPainel.CancelarContagem)));
        }

        ReconciliarColecoes(cartoes: cartoes, graficos: graficos, linhas: linhas, faixas: faixas);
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
        var cartoes = new List<CartaoPagina>(painel.Indicadores.Count);
        foreach (var indicador in painel.Indicadores)
        {
            cartoes.Add(new CartaoPagina(
                indicador.NomePtBr,
                FormatarIndicador(indicador),
                indicador.DetalhePtBr ?? string.Empty,
                Formatacao.Dica(indicador),
                Tons.Neutro,
                Array.Empty<double?>(),
                chave: $"ind:{indicador.Chave}"));
        }

        var graficos = new List<GraficoPagina>(painel.SeriesUltimaHora.Count);
        foreach (var serie in painel.SeriesUltimaHora)
        {
            graficos.Add(GraficoDe(serie, Tons.Destaque));
        }

        ReconciliarColecoes(cartoes: cartoes, graficos: graficos);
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
        var cartoes = new List<CartaoPagina>(6)
        {
            Cartao(Indicador(painel, ContratoPainel.ChavePotencia), "Potência agora", $"Perfil {painel.PerfilAtivoPtBr}", Tons.Neutro, chave: "potencia"),
            Cartao(Indicador(painel, ContratoPainel.ChaveConsumoHojeKwh), "Consumo hoje", "Acumulado de hoje", Tons.Neutro, chave: "consumo-hoje"),
            Cartao(Indicador(painel, ContratoPainel.ChaveCustoHoje), "Custo estimado hoje", "Tarifa × consumo de hoje", Tons.Neutro, chave: "custo-hoje"),
            Cartao(Indicador(painel, ContratoPainel.ChaveBateriaSaude), "Saúde da bateria", "Capacidade atual frente à original", Tons.Neutro, chave: "bateria-saude"),
            Cartao(Indicador(painel, ContratoPainel.ChaveBateriaCiclos), "Ciclos de carga", "Desde a instalação", Tons.Neutro, chave: "bateria-ciclos"),
            Cartao(Indicador(painel, ContratoPainel.ChaveAutonomia), "Autonomia", "No perfil atual", Tons.Neutro, chave: "autonomia"),
        };

        var graficos = new List<GraficoPagina>(1);
        var potencia = painel.SeriesUltimaHora.FirstOrDefault(s => s.Metrica == MetricaHistorico.PotenciaWatts);
        if (potencia is not null)
        {
            graficos.Add(GraficoDe(potencia, Tons.Destaque));
        }

        var acoes = new List<ComandoPagina>(4)
        {
            ComandoConfirmado("Desligar", AcaoPainel.IniciarDesligamento, "Desligar o notebook",
                "O notebook será desligado após a contagem de 30 s, que pode ser cancelada. Confirmar?", chave: "desligar"),
            ComandoConfirmado("Reiniciar", AcaoPainel.IniciarReinicio, "Reiniciar o notebook",
                "O notebook será reiniciado após a contagem de 30 s. Aplicativos abertos podem perder trabalho não salvo. Confirmar?", chave: "reiniciar"),
        };

        var faixas = new List<FaixaPagina>(2);

        // CP8 item 2: o botão de hibernar só aparece quando o Windows aceita hibernação. Indisponível: botão oculto com dica.
        var hibernacao = Indicador(painel, ChavesIndicadoresPainelEnergia.HibernacaoDisponivel);
        if (hibernacao is { Valor: >= 1, Origem: not OrigemValor.Indisponivel })
        {
            acoes.Add(ComandoConfirmado("Hibernar", AcaoPainel.IniciarHibernacao, "Hibernar o notebook",
                "O notebook entrará em hibernação após a contagem de 30 s. Confirmar?", perigo: false, chave: "hibernar"));
        }
        else
        {
            faixas.Add(new FaixaPagina(
                "Hibernação indisponível no Windows (powercfg /a): o botão está oculto. O desligamento nunca substitui a hibernação.",
                Tons.Neutro,
                null,
                chave: "hibernacao-indisponivel"));
        }

        acoes.Add(ComandoConfirmado("Suspender", AcaoPainel.IniciarSuspensao, "Suspender o notebook",
            "O notebook será suspenso após a contagem de 30 s. Confirmar?", perigo: false, chave: "suspender"));

        if (painel.ContagemEmAndamento is not null)
        {
            faixas.Add(FaixaContagem(painel.ContagemEmAndamento, ComandoAcao("Cancelar", AcaoPainel.CancelarContagem)));
        }

        ReconciliarColecoes(cartoes: cartoes, graficos: graficos, faixas: faixas, acoes: acoes);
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
        var linhas = new List<LinhaPagina>(painel.Aplicativos.Count + painel.Agentes.Count);
        var primeiroApp = true;
        foreach (var app in painel.Aplicativos)
        {
            var emExecucao = app.EstadoPtBr == "Em execução";
            linhas.Add(new LinhaPagina(
                app.NomePtBr,
                app.Favorito ? "Favorito" : "Autorizado",
                app.EstadoPtBr,
                emExecucao ? Tons.Destaque : Tons.Neutro,
                app.PodeAbrir ? ComandoAcao("Abrir", AcaoPainel.AbrirAplicativo, app.Id) : null,
                app.PodeFechar
                    ? ComandoConfirmado("Fechar", AcaoPainel.FecharAplicativo, "Fechar aplicativo",
                        $"Fechar {app.NomePtBr}? Trabalho não salvo pode ser perdido. Confirmar?", app.Id)
                    : null,
                secao: primeiroApp ? "Aplicativos autorizados" : null,
                chave: $"app:{app.Id}"));
            primeiroApp = false;
        }

        var primeiroAgente = true;
        foreach (var agente in painel.Agentes)
        {
            linhas.Add(new LinhaPagina(
                agente.NomePtBr,
                agente.CotaPtBr ?? "Sem cota informada",
                agente.EstadoPtBr,
                Tons.Roxo,
                null,
                null,
                secao: primeiroAgente ? "Agentes de IA" : null,
                chave: $"agente:{agente.Id}"));
            primeiroAgente = false;
        }

        var faixas = new[]
        {
            new FaixaPagina("Apps com tarefas ativas pedem confirmação antes de fechar.", Tons.Azul, null, chave: "aviso-apps"),
        };

        ReconciliarColecoes(linhas: linhas, faixas: faixas);
    }
}
