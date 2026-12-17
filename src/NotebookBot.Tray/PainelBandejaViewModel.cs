using System.ComponentModel;
using System.Runtime.CompilerServices;
using NotebookBot.Core;
using NotebookBot.Core.Aplicativos;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Telegram;

namespace NotebookBot.Tray;

/// <summary>
/// Modelo de visão da bandeja e painel do Notebook Bot em pt-BR (D19, D23, N1.4, N1.5, N2.3).
/// </summary>
public sealed class PainelBandejaViewModel : INotifyPropertyChanged
{
    private readonly IRelogio _relogio;
    private readonly ConfiguradorCaminhosExecutaveisLocais? _configuradorExecutaveis;
    private readonly Action<Action>? _despacharParaUi;
    private string _estadoServico = "Aguardando conexão local com o serviço";
    private EstadoConexaoIpcBandeja _estadoConexaoIpc = EstadoConexaoIpcBandeja.Desconectado;
    private string _textoEstadoConexao = "Desconectado do serviço local";
    private string _resumoUltimoEventoSessao = "Nenhuma ação de sessão recebida.";
    private string _estadoVinculoTelegram = "Telegram não vinculado localmente.";
    private string _codigoDesafioTemporario = string.Empty;
    private string _mensagemOperacaoVinculo = string.Empty;
    private string _tomMensagemOperacaoVinculo = "Neutro";
    private SolicitacaoVinculoPendente? _solicitacaoPendente;
    private AplicativoSessaoAutorizado _aplicativoConfigSelecionado = AplicativoSessaoAutorizado.T3Code;
    private string _caminhoExecutavelConfigurado = string.Empty;
    private string _mensagemConfiguracaoExecutavel = "Selecione um aplicativo autorizado e informe seu .exe local.";
    private DateTimeOffset _ultimaAtualizacaoUtc;
    private bool _painelVisivel;

    public PainelBandejaViewModel(IRelogio relogio)
        : this(relogio, null, null)
    {
    }

    public PainelBandejaViewModel(IRelogio relogio, Action<Action>? despacharParaUi)
        : this(relogio, null, despacharParaUi)
    {
    }

    public PainelBandejaViewModel(
        IRelogio relogio,
        ConfiguradorCaminhosExecutaveisLocais? configuradorExecutaveis,
        Action<Action>? despacharParaUi = null)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
        _configuradorExecutaveis = configuradorExecutaveis;
        _despacharParaUi = despacharParaUi;
        _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Titulo => IdentidadeProduto.TituloBandeja;
    public string Subtitulo => "Painel de bandeja do Windows";
    public string TextoAbrirPainel => "Abrir painel";
    public string TextoOcultarPainel => "Ocultar para a bandeja";
    public string TextoSair => "Sair";
    public string LimiteExpiracaoTexto => $"Regra D20 ativa: limite de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0}s";
    public string ModoSimuladoTexto => "Ações da sessão interativa integradas via IPC local autenticado (N4)";
    public DateTimeOffset UltimaAtualizacaoUtc => _ultimaAtualizacaoUtc;

    public string EstadoServico
    {
        get => _estadoServico;
        set
        {
            if (_estadoServico == value)
            {
                return;
            }

            _estadoServico = value;
            NotificarPropriedade();
        }
    }

    public EstadoConexaoIpcBandeja EstadoConexaoIpc
    {
        get => _estadoConexaoIpc;
        private set
        {
            if (_estadoConexaoIpc == value)
            {
                return;
            }

            _estadoConexaoIpc = value;
            NotificarPropriedade();
        }
    }

    public string TextoEstadoConexao
    {
        get => _textoEstadoConexao;
        private set
        {
            if (_textoEstadoConexao == value)
            {
                return;
            }

            _textoEstadoConexao = value;
            NotificarPropriedade();
        }
    }

    public string ResumoUltimoEventoSessao
    {
        get => _resumoUltimoEventoSessao;
        private set
        {
            if (_resumoUltimoEventoSessao == value)
            {
                return;
            }

            _resumoUltimoEventoSessao = value;
            NotificarPropriedade();
        }
    }

    public bool PainelVisivel
    {
        get => _painelVisivel;
        set
        {
            if (_painelVisivel == value)
            {
                return;
            }

            _painelVisivel = value;
            NotificarPropriedade();
        }
    }

    public string EstadoVinculoTelegram
    {
        get => _estadoVinculoTelegram;
        private set
        {
            if (_estadoVinculoTelegram == value)
            {
                return;
            }

            _estadoVinculoTelegram = value;
            NotificarPropriedade();
        }
    }

    public string CodigoDesafioTemporario
    {
        get => _codigoDesafioTemporario;
        private set
        {
            if (_codigoDesafioTemporario == value)
            {
                return;
            }

            _codigoDesafioTemporario = value;
            NotificarPropriedade();
            NotificarPropriedade(nameof(PossuiCodigoDesafio));
        }
    }

    public bool PossuiCodigoDesafio => !string.IsNullOrWhiteSpace(_codigoDesafioTemporario);

    public string MensagemOperacaoVinculo
    {
        get => _mensagemOperacaoVinculo;
        private set
        {
            if (_mensagemOperacaoVinculo == value)
            {
                return;
            }

            _mensagemOperacaoVinculo = value;
            NotificarPropriedade();
        }
    }

    public string TomMensagemOperacaoVinculo
    {
        get => _tomMensagemOperacaoVinculo;
        private set
        {
            if (_tomMensagemOperacaoVinculo == value)
            {
                return;
            }

            _tomMensagemOperacaoVinculo = value;
            NotificarPropriedade();
        }
    }

    public SolicitacaoVinculoPendente? SolicitacaoPendente
    {
        get => _solicitacaoPendente;
        private set
        {
            if (Equals(_solicitacaoPendente, value))
            {
                return;
            }

            _solicitacaoPendente = value;
            NotificarPropriedade();
            NotificarPropriedade(nameof(PossuiSolicitacaoPendente));
            NotificarPropriedade(nameof(TextoSolicitacaoPendente));
        }
    }

    public bool PossuiSolicitacaoPendente => _solicitacaoPendente is not null;

    public string TextoSolicitacaoPendente => _solicitacaoPendente is null
        ? "Nenhuma solicitação de vínculo pendente."
        : $"Confirmar vínculo do ID {_solicitacaoPendente.UserId}" +
          (string.IsNullOrWhiteSpace(_solicitacaoPendente.Username) ? string.Empty : $" (@{_solicitacaoPendente.Username})") +
          (_solicitacaoPendente.EhTrocaProprietario ? " [Troca de proprietário]" : string.Empty);

    public IReadOnlyList<DefinicaoAplicativoAutorizado> AplicativosAutorizados => CatalogoAplicativosAutorizados.Todos;

    public AplicativoSessaoAutorizado AplicativoConfigSelecionado
    {
        get => _aplicativoConfigSelecionado;
        set
        {
            if (_aplicativoConfigSelecionado == value)
            {
                return;
            }

            _aplicativoConfigSelecionado = value;
            NotificarPropriedade();
            CarregarCaminhoExecutavelSelecionado();
        }
    }

    public string CaminhoExecutavelConfigurado
    {
        get => _caminhoExecutavelConfigurado;
        set
        {
            if (_caminhoExecutavelConfigurado == value)
            {
                return;
            }

            _caminhoExecutavelConfigurado = value;
            NotificarPropriedade();
        }
    }

    public string MensagemConfiguracaoExecutavel
    {
        get => _mensagemConfiguracaoExecutavel;
        private set
        {
            if (_mensagemConfiguracaoExecutavel == value)
            {
                return;
            }

            _mensagemConfiguracaoExecutavel = value;
            NotificarPropriedade();
        }
    }

    public void CarregarCaminhoExecutavelSelecionado()
    {
        var caminho = _configuradorExecutaveis?.ObterCaminhoConfigurado(_aplicativoConfigSelecionado) ?? string.Empty;
        ExecutarNoContextoUi(() =>
        {
            CaminhoExecutavelConfigurado = caminho;
            MensagemConfiguracaoExecutavel = string.IsNullOrWhiteSpace(caminho)
                ? $"Nenhum executável local configurado para '{CatalogoAplicativosAutorizados.ObterNomeExibicao(_aplicativoConfigSelecionado)}'."
                : $"Executável configurado: {caminho}";
        });
    }

    public ResultadoOperacaoAplicativo ConfigurarCaminhoExecutavelLocal(
        AplicativoSessaoAutorizado aplicativo,
        string? caminhoExecutavel)
    {
        if (_configuradorExecutaveis is null)
        {
            const string msg = "Configurador local de executáveis não inicializado nesta instância da bandeja.";
            ExecutarNoContextoUi(() => MensagemConfiguracaoExecutavel = msg);
            return ResultadoOperacaoAplicativo.Falha(msg);
        }

        var resultado = _configuradorExecutaveis.ConfigurarCaminhoExecutavelLocal(aplicativo, caminhoExecutavel);
        var caminhoAtual = _configuradorExecutaveis.ObterCaminhoConfigurado(aplicativo) ?? string.Empty;

        ExecutarNoContextoUi(() =>
        {
            _aplicativoConfigSelecionado = aplicativo;
            NotificarPropriedade(nameof(AplicativoConfigSelecionado));
            CaminhoExecutavelConfigurado = resultado.Sucesso ? caminhoAtual : (caminhoExecutavel ?? string.Empty);
            MensagemConfiguracaoExecutavel = resultado.MensagemPtBr;
            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });

        return resultado;
    }

    public ResultadoOperacaoAplicativo RemoverCaminhoExecutavelLocal(AplicativoSessaoAutorizado aplicativo)
        => ConfigurarCaminhoExecutavelLocal(aplicativo, null);

    public void AtualizarEstadoIpc(EstadoConexaoIpcBandeja estado, string descricaoPtBr)
    {
        var textoRotulo = estado switch
        {
            EstadoConexaoIpcBandeja.Conectado => "Conectado (IPC local autenticado)",
            EstadoConexaoIpcBandeja.Conectando => "Conectando ao serviço...",
            EstadoConexaoIpcBandeja.Reconectando => "Reconectando ao serviço...",
            EstadoConexaoIpcBandeja.BloqueadoConfiguracao => "Bloqueado (configuração de segurança ausente)",
            EstadoConexaoIpcBandeja.RejeitadoSeguranca => "Rejeitado (falha de segurança do servidor)",
            EstadoConexaoIpcBandeja.VersaoIncompativel => "Incompatível (versão de protocolo IPC)",
            _ => "Desconectado do serviço local"
        };

        ExecutarNoContextoUi(() =>
        {
            EstadoConexaoIpc = estado;
            TextoEstadoConexao = textoRotulo;
            EstadoServico = SanitizadorLogSeguro.SanitizarTexto(descricaoPtBr);
            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    public void AtualizarEventoSessao(EventoSessaoIpc evento)
    {
        ArgumentNullException.ThrowIfNull(evento);

        ExecutarNoContextoUi(() =>
        {
            ResumoUltimoEventoSessao = SanitizadorLogSeguro.SanitizarTexto(evento.ResumoSeguro);
            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    public void AtualizarStatusVinculo(StatusVinculoIpc status)
    {
        ArgumentNullException.ThrowIfNull(status);

        ExecutarNoContextoUi(() =>
        {
            EstadoVinculoTelegram = status.PossuiProprietarioVinculado
                ? $"Proprietário vinculado: ID {status.ProprietarioUserId} (sessão v{status.VersaoSessao})"
                : "Telegram aguardando vínculo local seguro.";

            SolicitacaoPendente = status.SolicitacaoPendente;
            if (!status.PossuiDesafioAtivo)
            {
                CodigoDesafioTemporario = string.Empty;
            }

            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    public void RegistrarDesafioGerado(DesafioVinculoGeradoIpc desafio)
    {
        ArgumentNullException.ThrowIfNull(desafio);

        ExecutarNoContextoUi(() =>
        {
            CodigoDesafioTemporario = desafio.CodigoTemporario;
            TomMensagemOperacaoVinculo = "Neutro";
            MensagemOperacaoVinculo = $"Código temporário gerado (expira em 5 min: {desafio.ExpiraEmUtc:HH:mm:ss} UTC).";
            SolicitacaoPendente = null;
            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    public void RegistrarResultadoOperacaoVinculo(ResultadoOperacaoVinculoIpc resultado)
    {
        ArgumentNullException.ThrowIfNull(resultado);

        ExecutarNoContextoUi(() =>
        {
            TomMensagemOperacaoVinculo = resultado.Sucesso ? "Neutro" : "Vermelho";
            MensagemOperacaoVinculo = SanitizadorLogSeguro.SanitizarTexto(resultado.MensagemSeguraPtBr);
            if (resultado.StatusAtualizado is not null)
            {
                EstadoVinculoTelegram = resultado.StatusAtualizado.PossuiProprietarioVinculado
                    ? $"Proprietário vinculado: ID {resultado.StatusAtualizado.ProprietarioUserId} (sessão v{resultado.StatusAtualizado.VersaoSessao})"
                    : "Telegram aguardando vínculo local seguro.";
                SolicitacaoPendente = resultado.StatusAtualizado.SolicitacaoPendente;
                if (resultado.Sucesso && resultado.StatusAtualizado.PossuiProprietarioVinculado)
                {
                    CodigoDesafioTemporario = string.Empty;
                }
            }

            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    public void RegistrarMensagemOperacaoVinculo(string mensagemPtBr, bool ehErro = false)
    {
        ArgumentNullException.ThrowIfNull(mensagemPtBr);

        var mensagemSegura = SanitizadorLogSeguro.SanitizarTexto(mensagemPtBr);
        ExecutarNoContextoUi(() =>
        {
            TomMensagemOperacaoVinculo = ehErro ? "Vermelho" : "Neutro";
            MensagemOperacaoVinculo = mensagemSegura;
            _ultimaAtualizacaoUtc = _relogio.AgoraUtc;
            NotificarPropriedade(nameof(UltimaAtualizacaoUtc));
        });
    }

    private void ExecutarNoContextoUi(Action acao)
    {
        if (_despacharParaUi is not null)
        {
            _despacharParaUi(acao);
            return;
        }

        acao();
    }

    private void NotificarPropriedade([CallerMemberName] string? nomePropriedade = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nomePropriedade));
    }
}
