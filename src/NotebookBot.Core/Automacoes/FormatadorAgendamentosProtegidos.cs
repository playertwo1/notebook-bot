using System.Globalization;
using NotebookBot.Core.Aplicativos;

namespace NotebookBot.Core.Automacoes;

/// <summary>
/// Formatadores em pt-BR para ações, estados, gatilhos, resumos e relatórios de atividade
/// do agendador protegido (N6).
/// </summary>
internal sealed class FormatadorAgendamentosProtegidos
{
    private readonly Func<TimeZoneInfo> _obterFuso;

    public FormatadorAgendamentosProtegidos(Func<TimeZoneInfo>? obterFuso = null)
    {
        _obterFuso = obterFuso ?? FusoLocalAtual.Obter;
    }

    public static string NomeAcao(AcaoAgendamento acao) => acao switch
    {
        AcaoAgendamento.Desligar => "desligar",
        AcaoAgendamento.Reiniciar => "reiniciar",
        AcaoAgendamento.Hibernar => "hibernar",
        AcaoAgendamento.Suspender => "suspender",
        AcaoAgendamento.AbrirAplicativo => "abrir app",
        AcaoAgendamento.FecharAplicativo => "fechar app",
        _ => acao.ToString()
    };

    public static string NomeEstado(EstadoAgendamentoProtegido estado) => estado switch
    {
        EstadoAgendamentoProtegido.Pendente => "pendente",
        EstadoAgendamentoProtegido.AguardandoConclusao => "aguardando conclusão",
        EstadoAgendamentoProtegido.AguardandoPrazo => "aguardando prazo",
        EstadoAgendamentoProtegido.AguardandoAutorizacao => "aguardando autorização",
        EstadoAgendamentoProtegido.AtrasadoAguardandoDecisao => "atrasado, aguardando decisão",
        EstadoAgendamentoProtegido.Disparando => "executando",
        EstadoAgendamentoProtegido.Concluido => "concluído",
        EstadoAgendamentoProtegido.Cancelado => "cancelado",
        EstadoAgendamentoProtegido.Interrompido => "interrompido",
        EstadoAgendamentoProtegido.Falhou => "falhou",
        _ => estado.ToString()
    };

    public static string DescreverAcao(AgendamentoProtegido a, AcaoAgendamento? acaoEfetiva = null)
    {
        var acao = acaoEfetiva ?? a.Acao;
        return a.Aplicativo is { } app && acao is AcaoAgendamento.AbrirAplicativo or AcaoAgendamento.FecharAplicativo
            ? $"{NomeAcao(acao)} {CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}"
            : NomeAcao(acao);
    }

    public string DescreverCurto(AgendamentoProtegido a)
        => $"{a.IdCurto}: {DescreverAcao(a)} — {DescreverGatilho(a.Gatilho, a.ExecutarEmUtc)} — {NomeEstado(a.Estado)}";

    public string DescreverGatilho(GatilhoAgendamento gatilho, DateTimeOffset? executarEmUtc)
    {
        if (gatilho == GatilhoAgendamento.QuandoAgentesTerminarem || executarEmUtc is null)
        {
            return "quando todos os agentes terminarem";
        }

        var local = TimeZoneInfo.ConvertTime(executarEmUtc.Value, _obterFuso());
        return $"em {local.ToString("dd/MM HH:mm", CultureInfo.GetCultureInfo("pt-BR"))} (horário local)";
    }

    public string Resumir(SolicitacaoAgendamento s)
    {
        var acao = s.Aplicativo is { } app
            ? $"{NomeAcao(s.Acao)} {CatalogoAplicativosAutorizados.ObterNomeExibicao(app)}"
            : NomeAcao(s.Acao);
        var politica = s.Acao switch
        {
            AcaoAgendamento.AbrirAplicativo => "executa direto no horário",
            AcaoAgendamento.FecharAplicativo => "sempre pede autorização no horário",
            _ => s.Politica switch
            {
                PoliticaAgendamento.AguardarConclusao => "com trabalho ativo, aguarda a conclusão (limite de 24 h)",
                PoliticaAgendamento.AguardarPrazoEHibernar =>
                    $"com trabalho ativo, aguarda até {(s.PrazoHibernacao ?? GerenciadorAgendamentosProtegidos.PrazoHibernacaoPadrao).TotalMinutes:0} min e então hiberna",
                PoliticaAgendamento.Cancelar => "com trabalho ativo, cancela",
                _ => "com trabalho ativo, pede autorização (cancela em 15 min sem resposta)"
            }
        };
        var texto = $"{acao} {DescreverGatilho(s.Gatilho, s.ExecutarEmUtc)}; {politica}.";
        return string.IsNullOrWhiteSpace(s.AvisoPtBr) ? texto : $"{texto} {s.AvisoPtBr}";
    }

    public static string DescreverAtividade(RelatorioAtividade r)
    {
        var partes = new List<string>();
        if (r.Itens.Count > 0)
        {
            partes.Add($"Trabalho ativo detectado: {string.Join("; ", r.Itens.Select(i => i.DescricaoPtBr))}.");
        }

        if (r.Estado == EstadoAtividade.Desconhecida || r.FontesIndisponiveisPtBr.Count > 0)
        {
            partes.Add($"Não foi possível confirmar o término do trabalho ({JuntarFontes(r)}); tratado como trabalho ativo.");
        }

        if (r.NaoVerificaveisPtBr.Count > 0)
        {
            partes.Add($"Não verificável: {string.Join(", ", r.NaoVerificaveisPtBr)}.");
        }

        return string.Join(" ", partes);
    }

    public static string JuntarFontes(RelatorioAtividade r)
        => r.FontesIndisponiveisPtBr.Count > 0 ? string.Join("; ", r.FontesIndisponiveisPtBr) : "estado desconhecido";
}
