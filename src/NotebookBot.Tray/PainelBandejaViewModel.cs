using System.ComponentModel;
using System.Runtime.CompilerServices;
using NotebookBot.Core;
using NotebookBot.Core.Ipc;

namespace NotebookBot.Tray;

/// <summary>
/// Modelo de visão da bandeja e painel do Notebook Bot em pt-BR (D19, D23, N1.4, N1.5).
/// </summary>
public sealed class PainelBandejaViewModel : INotifyPropertyChanged
{
    private readonly IRelogio _relogio;
    private readonly Action<Action>? _despacharParaUi;
    private string _estadoServico = "Aguardando conexão local com o serviço";
    private EstadoConexaoIpcBandeja _estadoConexaoIpc = EstadoConexaoIpcBandeja.Desconectado;
    private string _textoEstadoConexao = "Desconectado do serviço local";
    private string _resumoUltimoEventoSessao = "Nenhuma ação de sessão simulada recebida.";
    private DateTimeOffset _ultimaAtualizacaoUtc;
    private bool _painelVisivel;

    public PainelBandejaViewModel(IRelogio relogio)
        : this(relogio, null)
    {
    }

    public PainelBandejaViewModel(IRelogio relogio, Action<Action>? despacharParaUi)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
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
    public string ModoSimuladoTexto => "Ações da sessão interativa em modo estritamente simulado (N1)";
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
