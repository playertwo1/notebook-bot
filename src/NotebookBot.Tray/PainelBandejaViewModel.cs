using System.ComponentModel;
using System.Runtime.CompilerServices;
using NotebookBot.Core;

namespace NotebookBot.Tray;

/// <summary>
/// Modelo de visão mínimo da bandeja e painel inicial do Notebook Bot em pt-BR (D19, D23).
/// </summary>
public sealed class PainelBandejaViewModel : INotifyPropertyChanged
{
    private readonly IRelogio _relogio;
    private string _estadoServico = "Aguardando conexão local com o serviço";
    private bool _painelVisivel;

    public PainelBandejaViewModel(IRelogio relogio)
    {
        _relogio = relogio ?? throw new ArgumentNullException(nameof(relogio));
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Titulo => IdentidadeProduto.TituloBandeja;
    public string Subtitulo => "Painel de bandeja do Windows";
    public string TextoAbrirPainel => "Abrir painel";
    public string TextoOcultarPainel => "Ocultar para a bandeja";
    public string TextoSair => "Sair";
    public string LimiteExpiracaoTexto => $"Regra D20 ativa: limite de {AvaliadorExpiracaoComandos.LimiteExpiracaoPadrao.TotalSeconds:0}s";
    public DateTimeOffset UltimaAtualizacaoUtc => _relogio.AgoraUtc;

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

    private void NotificarPropriedade([CallerMemberName] string? nomePropriedade = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nomePropriedade));
    }
}
