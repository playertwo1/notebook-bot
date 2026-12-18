using System.IO;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Painel;

namespace NotebookBot.Tray;

public enum EstadoConexaoIpcBandeja
{
    Desconectado = 0,
    Conectando = 1,
    Conectado = 2,
    Reconectando = 3,
    BloqueadoConfiguracao = 4,
    RejeitadoSeguranca = 5,
    VersaoIncompativel = 6
}

/// <summary>
/// Operações de vínculo do Telegram e rotação de token enviadas ao serviço via IPC local.
/// </summary>
public interface IOperacoesVinculoIpc
{
    Task<DesafioVinculoGeradoIpc> GerarDesafioVinculoAsync(bool ehTrocaProprietario, CancellationToken cancellationToken);

    Task<ResultadoOperacaoVinculoIpc> ConfirmarVinculoAsync(Guid solicitacaoId, long userIdEsperado, CancellationToken cancellationToken);

    Task<ResultadoOperacaoVinculoIpc> RejeitarVinculoAsync(Guid solicitacaoId, CancellationToken cancellationToken);

    Task<ResultadoOperacaoVinculoIpc> RotacionarTokenAsync(string novoTokenBot, CancellationToken cancellationToken);
}

/// <summary>Operações IPC de vínculo do Telegram e rotação de token usadas pela página Configurações.</summary>
public interface IClienteVinculoTelegramBandeja : IOperacoesVinculoIpc
{
}

/// <summary>
/// Gerencia reconexão automática da bandeja WPF ao serviço Windows via IPC local autenticado (N1.4, D13).
/// </summary>
public sealed class GerenciadorConexaoIpcBandeja : IClienteVinculoTelegramBandeja, IAsyncDisposable
{
    private readonly OpcoesIpcCliente _opcoes;
    private readonly IRelogio _relogio;
    private readonly IResolvedorIdentidadePipe _resolvedorIdentidade;
    private readonly IDespachanteAcoesSessao _despachanteSessao;
    private readonly PainelBandejaViewModel _viewModel;
    private readonly object _travaCliente = new();
    private ClienteIpcNamedPipe? _clienteAtivo;
    private EstadoConexaoIpcBandeja _estadoAtual = EstadoConexaoIpcBandeja.Desconectado;
    private int _tentativasReconexao;
    private int _disposed;

    public GerenciadorConexaoIpcBandeja(
        OpcoesIpcCliente opcoes,
        IRelogio relogio,
        IResolvedorIdentidadePipe resolvedorIdentidade,
        IDespachanteAcoesSessao despachanteSessao,
        PainelBandejaViewModel viewModel)
    {
        _opcoes = opcoes ?? throw new ArgumentNullException(nameof(opcoes));
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _resolvedorIdentidade = resolvedorIdentidade ?? throw new ArgumentNullException(nameof(resolvedorIdentidade));
        _despachanteSessao = despachanteSessao ?? throw new ArgumentNullException(nameof(despachanteSessao));
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));

        if (_despachanteSessao is IObservadorEventosSessaoIpc observador)
        {
            observador.EventoGerado += AoGerarEventoSessao;
        }
    }

    public event Action<EstadoConexaoIpcBandeja>? EstadoAlterado;

    /// <summary>PainelInvalidado vindo do serviço pelo cliente conectado.</summary>
    public event Action? PainelInvalidado;

    public EstadoConexaoIpcBandeja EstadoAtual => _estadoAtual;
    public int TentativasReconexao => Volatile.Read(ref _tentativasReconexao);
    public EstadoServicoIpc? UltimoEstadoServico { get; private set; }

    public async Task ExecutarLoopAsync(CancellationToken cancellationToken)
    {
        if (!_opcoes.EstaConfigurado)
        {
            AtualizarEstado(
                EstadoConexaoIpcBandeja.BloqueadoConfiguracao,
                "IPC bloqueado: configuração de segurança do servidor ausente.");
            return;
        }

        var tentativa = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            AtualizarEstado(
                tentativa == 0 ? EstadoConexaoIpcBandeja.Conectando : EstadoConexaoIpcBandeja.Reconectando,
                tentativa == 0
                    ? "Conectando ao serviço local do Notebook Bot..."
                    : $"Reconectando ao serviço local (tentativa {tentativa})...");

            await using var cliente = new ClienteIpcNamedPipe(
                _opcoes,
                _relogio,
                _resolvedorIdentidade,
                _despachanteSessao);

            try
            {
                await cliente.ConectarAsync(cancellationToken).ConfigureAwait(false);
                DefinirClienteAtivo(cliente);
                tentativa = 0;

                var estadoInicial = await cliente.SolicitarEstadoServicoAsync(cancellationToken).ConfigureAwait(false);
                UltimoEstadoServico = estadoInicial;

                AtualizarEstado(
                    EstadoConexaoIpcBandeja.Conectado,
                    $"Conectado ao serviço local ({estadoInicial.ResumoSeguro})");

                await MonitorarSessaoConectadaAsync(cliente, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                AtualizarEstado(EstadoConexaoIpcBandeja.Desconectado, TextosUsuario.ConexaoLocalEncerrada);
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                AtualizarEstado(
                    EstadoConexaoIpcBandeja.RejeitadoSeguranca,
                    TextosUsuario.ConexaoLocalRejeitada(SanitizadorLogSeguro.SanitizarTexto(ex.Message)));
                break;
            }
            catch (VersaoProtocoloIncompativelIpcException ex)
            {
                AtualizarEstado(
                    EstadoConexaoIpcBandeja.VersaoIncompativel,
                    TextosUsuario.VersaoServicoIncompativel(SanitizadorLogSeguro.SanitizarTexto(ex.Message)));
                break;
            }
            catch (Exception ex) when (EhErroRecuperavelConexao(ex))
            {
                tentativa++;
                Interlocked.Increment(ref _tentativasReconexao);
                var atraso = _opcoes.PoliticaReconexao.CalcularAtraso(tentativa);

                AtualizarEstado(
                    EstadoConexaoIpcBandeja.Reconectando,
                    $"Serviço indisponível ({SanitizadorLogSeguro.SanitizarTexto(ex.Message, 160)}). Nova tentativa em {atraso.TotalMilliseconds:0} ms.");

                try
                {
                    await Task.Delay(atraso, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    AtualizarEstado(EstadoConexaoIpcBandeja.Desconectado, "Reconexão cancelada.");
                    break;
                }
            }
            finally
            {
                LimparClienteAtivo(cliente);
            }
        }
    }

    public async Task<PongIpc> EnviarPingAsync(CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        return await cliente.EnviarPingAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<EstadoServicoIpc> SolicitarEstadoServicoAsync(CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var estado = await cliente.SolicitarEstadoServicoAsync(cancellationToken).ConfigureAwait(false);
        UltimoEstadoServico = estado;
        return estado;
    }

    public async Task<PainelServicoIpc> ObterPainelAsync(CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        return await cliente.ObterPainelAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<ResultadoAcaoPainelIpc> ExecutarAcaoPainelAsync(
        SolicitacaoAcaoPainelIpc solicitacao,
        CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        return await cliente.ExecutarAcaoPainelAsync(solicitacao, cancellationToken).ConfigureAwait(false);
    }

    public async Task<StatusVinculoIpc> AtualizarStatusVinculoAsync(CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var status = await cliente.SolicitarStatusVinculoAsync(cancellationToken).ConfigureAwait(false);
        _viewModel.AtualizarStatusVinculo(status);
        return status;
    }

    public async Task<DesafioVinculoGeradoIpc> GerarDesafioVinculoAsync(
        bool ehTrocaProprietario,
        CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var desafio = await cliente.GerarDesafioVinculoAsync(ehTrocaProprietario, cancellationToken).ConfigureAwait(false);
        _viewModel.RegistrarDesafioGerado(desafio);
        return desafio;
    }

    public async Task<ResultadoOperacaoVinculoIpc> ConfirmarVinculoAsync(
        Guid solicitacaoId,
        long userIdEsperado,
        CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var resultado = await cliente.ConfirmarVinculoAsync(solicitacaoId, userIdEsperado, cancellationToken).ConfigureAwait(false);
        _viewModel.RegistrarResultadoOperacaoVinculo(resultado);
        return resultado;
    }

    public async Task<ResultadoOperacaoVinculoIpc> RejeitarVinculoAsync(
        Guid solicitacaoId,
        CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var resultado = await cliente.RejeitarVinculoAsync(solicitacaoId, cancellationToken).ConfigureAwait(false);
        _viewModel.RegistrarResultadoOperacaoVinculo(resultado);
        return resultado;
    }

    public async Task<ResultadoOperacaoVinculoIpc> RotacionarTokenAsync(
        string novoTokenBot,
        CancellationToken cancellationToken)
    {
        var cliente = ObterClienteAtivo();
        var resultado = await cliente.RotacionarTokenAsync(novoTokenBot, cancellationToken).ConfigureAwait(false);
        _viewModel.RegistrarResultadoOperacaoVinculo(resultado);
        return resultado;
    }

    private async Task MonitorarSessaoConectadaAsync(ClienteIpcNamedPipe cliente, CancellationToken cancellationToken)
    {
        var tarefaLeitura = cliente.AguardarDesconexaoAsync(cancellationToken);

        while (!cancellationToken.IsCancellationRequested && !tarefaLeitura.IsCompleted)
        {
            var tarefaEspera = Task.Delay(_opcoes.PoliticaTimeout.IntervaloPing, cancellationToken);
            var concluida = await Task.WhenAny(tarefaLeitura, tarefaEspera).ConfigureAwait(false);

            if (ReferenceEquals(concluida, tarefaLeitura))
            {
                await tarefaLeitura.ConfigureAwait(false);
                break;
            }

            await tarefaEspera.ConfigureAwait(false);
            await cliente.EnviarPingAsync(cancellationToken).ConfigureAwait(false);
        }

        if (!tarefaLeitura.IsCompleted)
        {
            return;
        }

        await tarefaLeitura.ConfigureAwait(false);
        if (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException("O serviço local encerrou ou reiniciou o canal IPC.");
        }
    }

    private static bool EhErroRecuperavelConexao(Exception ex)
    {
        return ex is IOException
            or TimeoutException
            or InvalidDataException;
    }

    private ClienteIpcNamedPipe ObterClienteAtivo()
    {
        lock (_travaCliente)
        {
            if (_clienteAtivo is null || !_clienteAtivo.EstaConectado)
            {
                throw new IOException("A bandeja não está conectada ao serviço IPC no momento.");
            }

            return _clienteAtivo;
        }
    }

    private void DefinirClienteAtivo(ClienteIpcNamedPipe cliente)
    {
        lock (_travaCliente)
        {
            _clienteAtivo = cliente;
        }

        cliente.PainelInvalidado += AoReceberPainelInvalidado;
    }

    private void LimparClienteAtivo(ClienteIpcNamedPipe cliente)
    {
        cliente.PainelInvalidado -= AoReceberPainelInvalidado;
        lock (_travaCliente)
        {
            if (ReferenceEquals(_clienteAtivo, cliente))
            {
                _clienteAtivo = null;
            }
        }
    }

    private void AoReceberPainelInvalidado()
    {
        PainelInvalidado?.Invoke();
    }

    private void AoGerarEventoSessao(EventoSessaoIpc evento)
    {
        _viewModel.AtualizarEventoSessao(evento);
    }

    private void AtualizarEstado(EstadoConexaoIpcBandeja novoEstado, string descricaoPtBr)
    {
        _estadoAtual = novoEstado;
        _viewModel.AtualizarEstadoIpc(novoEstado, descricaoPtBr);
        EstadoAlterado?.Invoke(novoEstado);
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }

        if (_despachanteSessao is IObservadorEventosSessaoIpc observador)
        {
            observador.EventoGerado -= AoGerarEventoSessao;
        }

        return ValueTask.CompletedTask;
    }
}
