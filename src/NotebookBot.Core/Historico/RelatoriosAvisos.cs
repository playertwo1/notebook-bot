using System.Globalization;
using System.Text;
using NotebookBot.Core.Energia;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Relatórios automáticos (D4 itens 24–26, N7.1 item 7): diário às 22:00 locais (dia corrente), semanal aos domingos
/// às 20:00 locais (últimos 7 dias) e resumo ao desligar. Cada relatório periódico é enviado uma vez por chave de
/// período, persistida: reiniciar o serviço não duplica o envio. O texto mostra a origem de cada valor.
/// </summary>
public sealed class RelatoriosAvisos
{
    public const int HoraDiario = 22;
    public const int HoraSemanal = 20;
    public const int MaximoRelatoriosLembrados = 60;
    private const int LimiteCaracteresMensagem = 3500;

    private static readonly CultureInfo PtBr = CultureInfo.GetCultureInfo("pt-BR");

    private readonly IRelogio _relogio;
    private readonly RepositorioEstadoAvisos _repositorio;
    private readonly ICentralAvisos _central;
    private readonly IAnaliticoHistorico _analitico;
    private readonly Func<TimeZoneInfo> _fuso;

    public RelatoriosAvisos(
        IRelogio relogio,
        RepositorioEstadoAvisos repositorio,
        ICentralAvisos central,
        IAnaliticoHistorico analitico,
        Func<TimeZoneInfo>? fusoHorario = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        _central = central ?? throw new ArgumentNullException(nameof(central));
        _analitico = analitico ?? throw new ArgumentNullException(nameof(analitico));
        _fuso = fusoHorario ?? (() => TimeZoneInfo.Local);
    }

    /// <summary>Envia os relatórios periódicos devidos neste instante (no máximo um de cada por período).</summary>
    public async Task<IReadOnlyList<TipoAviso>> AvaliarAsync(CancellationToken cancellationToken = default)
    {
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var local = TimeZoneInfo.ConvertTime(agora, _fuso());
        var dia = DateOnly.FromDateTime(local.DateTime);
        var emitidos = new List<TipoAviso>();

        if (local.Hour >= HoraDiario)
        {
            var chave = $"diario:{dia:yyyy-MM-dd}";
            if (!JaEnviado(chave))
            {
                var texto = await MontarTextoAsync(
                    PeriodoRelatorio.Hoje,
                    $"Relatório diário de uso ({dia:dd/MM/yyyy})",
                    cancellationToken).ConfigureAwait(false);
                await EmitirPeriodicoAsync(TipoAviso.RelatorioDiario, chave, texto, agora, cancellationToken).ConfigureAwait(false);
                emitidos.Add(TipoAviso.RelatorioDiario);
            }
        }

        if (local.DayOfWeek == DayOfWeek.Sunday && local.Hour >= HoraSemanal)
        {
            var chave = $"semanal:{dia:yyyy-MM-dd}";
            if (!JaEnviado(chave))
            {
                var texto = await MontarTextoAsync(
                    PeriodoRelatorio.Ultimos7Dias,
                    $"Relatório semanal de desempenho e consumo (até {dia:dd/MM/yyyy})",
                    cancellationToken).ConfigureAwait(false);
                await EmitirPeriodicoAsync(TipoAviso.RelatorioSemanal, chave, texto, agora, cancellationToken).ConfigureAwait(false);
                emitidos.Add(TipoAviso.RelatorioSemanal);
            }
        }

        return emitidos;
    }

    /// <summary>
    /// Resumo ao desligar (D4 item 26): consumo, temperaturas máximas e aplicativos mais usados do dia, mais o
    /// resumo pré-desligamento já existente. Cooldown de 30 min evita repetir em contagens seguidas.
    /// </summary>
    public async Task EmitirResumoAoDesligarAsync(ResumoPreDesligamento resumo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(resumo);
        var agora = _relogio.AgoraUtc.ToUniversalTime();
        var texto = await MontarTextoAsync(
            PeriodoRelatorio.Hoje,
            $"Resumo ao desligar. {resumo.ObservacoesPtBr}",
            cancellationToken).ConfigureAwait(false);

        await _central.EmitirAsync(
            new AvisoSolicitado(TipoAviso.ResumoAoDesligar, "ao-desligar", texto, SeveridadeAviso.Informativo, agora),
            cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Texto de relatório com cada indicador, sua origem (Medido/Estimado/Indisponível) e observação.</summary>
    public async Task<string> MontarTextoAsync(PeriodoRelatorio periodo, string cabecalho, CancellationToken cancellationToken)
    {
        RelatorioPeriodo relatorio;
        try
        {
            relatorio = await _analitico.GerarRelatorioAsync(periodo, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"{cabecalho}\nNão foi possível gerar os indicadores agora ({ex.GetType().Name}). Os valores não foram inventados.";
        }

        return FormatarRelatorio(cabecalho, relatorio);
    }

    public static string FormatarRelatorio(string cabecalho, RelatorioPeriodo relatorio)
    {
        var linhas = new StringBuilder();
        linhas.AppendLine(cabecalho);
        linhas.AppendLine($"Período: {relatorio.TituloPtBr}.");

        foreach (var indicador in relatorio.Indicadores)
        {
            var valor = indicador.Valor is { } v && indicador.Origem != OrigemValor.Indisponivel
                ? $"{v.ToString("0.##", PtBr)}{(string.IsNullOrWhiteSpace(indicador.Unidade) ? string.Empty : " " + indicador.Unidade)}"
                : "Indisponível";
            linhas.Append($"- {indicador.NomePtBr}: {valor} [{RotuloOrigem(indicador.Origem)}]");
            if (!string.IsNullOrWhiteSpace(indicador.ObservacaoPtBr))
            {
                linhas.Append($" ({indicador.ObservacaoPtBr})");
            }

            linhas.AppendLine();
        }

        linhas.Append($"Eventos registrados no período: {relatorio.Eventos.Count}.");
        var texto = linhas.ToString();
        return texto.Length <= LimiteCaracteresMensagem ? texto : texto[..LimiteCaracteresMensagem] + "…";
    }

    private static string RotuloOrigem(OrigemValor origem) => origem switch
    {
        OrigemValor.Medido => "Medido",
        OrigemValor.Estimado => "Estimado",
        _ => "Indisponível"
    };

    private async Task EmitirPeriodicoAsync(TipoAviso tipo, string chave, string texto, DateTimeOffset agora, CancellationToken cancellationToken)
    {
        await _central.EmitirAsync(
            new AvisoSolicitado(tipo, chave, texto, SeveridadeAviso.Informativo, agora),
            cancellationToken).ConfigureAwait(false);

        // Marca após a aceitação pela central: se o envio falhar, a central guarda na outbox e reenvia; nunca se perde.
        _repositorio.Atualizar(e => e with
        {
            RelatoriosEnviados = e.RelatoriosEnviados
                .Append(chave)
                .TakeLast(MaximoRelatoriosLembrados)
                .ToArray()
        });
    }

    private bool JaEnviado(string chave) => _repositorio.Carregar().RelatoriosEnviados.Contains(chave);
}
