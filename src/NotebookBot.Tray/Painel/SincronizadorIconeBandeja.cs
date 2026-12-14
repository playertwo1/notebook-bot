namespace NotebookBot.Tray.Painel;

/// <summary>
/// Mantém o estado do ícone da bandeja alinhado ao serviço sem timer (CP8 item 1). Uma busca ao conectar e uma
/// busca a cada <c>PainelInvalidado</c>, valendo também com a janela e o painel compacto fechados. Nunca busca
/// por conta própria: sem evento, sem chamada.
/// </summary>
public sealed class SincronizadorIconeBandeja
{
    private readonly ContextoPainel _contexto;

    public SincronizadorIconeBandeja(ContextoPainel contexto)
    {
        _contexto = contexto ?? throw new ArgumentNullException(nameof(contexto));
    }

    /// <summary>Chamado quando a conexão IPC passa a Conectado. <see cref="ContextoPainel.ObterPainelAsync"/> nunca lança.</summary>
    public Task AoConectarAsync()
        => _contexto.ObterPainelAsync();

    /// <summary>Chamado a cada PainelInvalidado vindo do serviço.</summary>
    public Task AoPainelInvalidadoAsync()
        => _contexto.ObterPainelAsync();
}
