using NotebookBot.Core.Ipc;

namespace NotebookBot.Core.Aplicativos;

/// <summary>
/// Estado interno sincronizado, travas compartilhadas, conjuntos de observação e log seguro
/// utilizados pelos colaboradores de GerenciadorAplicativosEAgentes.
/// </summary>
internal sealed class EstadoInternoAplicativosEAgentes
{
    private readonly Action<string>? _registrarLogSeguro;
    private readonly Action<string>? _emitirEventoLogSeguro;

    public EstadoInternoAplicativosEAgentes(
        IRepositorioEstadoAplicativos repositorio,
        IRelogio relogio,
        Action<string>? registrarLogSeguro = null,
        Action<string>? emitirEventoLogSeguro = null)
    {
        Repositorio = repositorio ?? throw new ArgumentNullException(nameof(repositorio));
        Relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _registrarLogSeguro = registrarLogSeguro;
        _emitirEventoLogSeguro = emitirEventoLogSeguro;
    }

    public IRepositorioEstadoAplicativos Repositorio { get; }

    public IRelogio Relogio { get; }

    public object Trava { get; } = new();

    public SemaphoreSlim TravaRestauracao { get; } = new(1, 1);

    public bool SessaoIndisponivelAlertada { get; set; }

    public HashSet<AplicativoSessaoAutorizado> ObservadosEmExecucao { get; } = [];

    public HashSet<AplicativoSessaoAutorizado> AlertasSemRespostaEmitidos { get; } = [];

    public HashSet<AplicativoSessaoAutorizado> AlertasIntervencaoEmitidos { get; } = [];

    public EstadoCatalogoAplicativos ObterEstadoAtual()
    {
        lock (Trava)
        {
            return Repositorio.CarregarOuCriarPadrao();
        }
    }

    public ConfiguracaoAplicativoAutorizado? ObterConfiguracao(AplicativoSessaoAutorizado app)
        => ObterEstadoAtual().Aplicativos.FirstOrDefault(a => a.Aplicativo == app);

    public void RegistrarRejeicaoForaDaAllowlist(string operacao, string? identificador)
    {
        var id = SanitizadorLogSeguro.SanitizarTexto(identificador ?? string.Empty, 24);
        var mensagem = SanitizadorLogSeguro.SanitizarTexto(
            $"Tentativa rejeitada por allowlist: operação '{operacao}' com aplicativo fora da lista autorizada (identificador='{id}').");
        _registrarLogSeguro?.Invoke(mensagem);
        _emitirEventoLogSeguro?.Invoke(mensagem);
    }
}
