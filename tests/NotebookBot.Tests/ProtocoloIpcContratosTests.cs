using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NotebookBot.Core.Ipc;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ProtocoloIpcContratosTests
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 13, 14, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData(0, false)]
    [InlineData(-1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public void VersaoProtocolo_DeveAceitarSomenteFaixaSuportada(int versao, bool esperado)
    {
        Assert.Equal(esperado, ProtocoloIpc.EhVersaoCompativel(versao));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(@"sub\pipe")]
    [InlineData("sub/pipe")]
    [InlineData("pipe..invalido")]
    public void NomePipeInvalido_DeveFalharValidacao(string? nomePipe)
    {
        Assert.Throws<InvalidOperationException>(() => ProtocoloIpc.ValidarNomePipe(nomePipe));
    }

    [Fact]
    public void PoliticaReconexao_CalculaBackoffExponencialLimitadoAoTeto()
    {
        var politica = new PoliticaReconexaoIpc(
            AtrasoInicial: TimeSpan.FromMilliseconds(100),
            AtrasoMaximo: TimeSpan.FromMilliseconds(500),
            FatorBackoff: 2.0);

        Assert.Equal(TimeSpan.FromMilliseconds(100), politica.CalcularAtraso(1));
        Assert.Equal(TimeSpan.FromMilliseconds(200), politica.CalcularAtraso(2));
        Assert.Equal(TimeSpan.FromMilliseconds(400), politica.CalcularAtraso(3));
        Assert.Equal(TimeSpan.FromMilliseconds(500), politica.CalcularAtraso(4));
        Assert.Equal(TimeSpan.FromMilliseconds(500), politica.CalcularAtraso(20));
    }

    [Fact]
    public void EnquadramentoIpc_DeveRejeitarQuadroAcimaDoLimiteAntesDeAlocarBuffer()
    {
        using var stream = new MemoryStream();
        // Cabeçalho indicando 200 MiB (acima do limite de 64 KiB) sem payload alocado.
        stream.Write(BitConverter.GetBytes(200 * 1024 * 1024));
        stream.Position = 0;

        var ex = Assert.ThrowsAsync<InvalidDataException>(async () =>
            await EnquadramentoIpc.LerEnvelopeAsync(
                stream,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(1),
                CancellationToken.None));

        Assert.NotNull(ex);
    }

    [Fact]
    public void ComandoSessaoIpc_AceitaSomenteAcoesEAplicativosTipadosDoCatalogo()
    {
        var apagarTela = new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc);
        var abrirT3 = new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.T3Code, BaseUtc);
        var abrirSemApp = new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.Nenhum, BaseUtc);
        var apagarComApp = new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.OpenUsage, BaseUtc);
        var acaoDesconhecida = new ComandoSessaoIpc(Guid.NewGuid(), (TipoAcaoSessao)999, AplicativoSessaoAutorizado.Nenhum, BaseUtc);

        Assert.True(apagarTela.Validar(out _));
        Assert.True(abrirT3.Validar(out _));
        Assert.False(abrirSemApp.Validar(out _));
        Assert.False(apagarComApp.Validar(out _));
        Assert.False(acaoDesconhecida.Validar(out _));
    }

    [Fact]
    public async Task DespachanteAcoesSessaoSimulado_ExecutaSomenteAcoesSimuladasSemEfeitoNoHost()
    {
        var relogio = new RelogioFalso(BaseUtc);
        var despachante = new DespachanteAcoesSessaoSimulado(relogio);

        var evApagar = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ApagarTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evApagar.Status);
        Assert.True(evApagar.ModoSimulado);
        Assert.True(despachante.TelaApagadaSimulada);

        var evAbrir = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.AbrirAplicativoAutorizado, AplicativoSessaoAutorizado.Claude, BaseUtc),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evAbrir.Status);
        Assert.True(evAbrir.ModoSimulado);
        Assert.Contains(AplicativoSessaoAutorizado.Claude, despachante.ObterAplicativosAbertosSimulados());

        var evReacender = await despachante.DespacharAsync(
            new ComandoSessaoIpc(Guid.NewGuid(), TipoAcaoSessao.ReacenderTela, AplicativoSessaoAutorizado.Nenhum, BaseUtc),
            CancellationToken.None);
        Assert.Equal(StatusExecucaoSessao.SimuladoComSucesso, evReacender.Status);
        Assert.False(despachante.TelaApagadaSimulada);
    }

    [Fact]
    public void AclPipeWindows_IncluiSystemEProprietarioNegaRedeEExcluiTodosOuUsuariosGenericos()
    {
        var sidProprietario = new SecurityIdentifier("S-1-5-21-123456789-123456789-123456789-1001");
        var acl = FabricaAclPipeWindows.CriarAclServidor(sidProprietario);
        var regras = acl.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<PipeAccessRule>()
            .ToArray();

        var networkSid = new SecurityIdentifier(WellKnownSidType.NetworkSid, null);
        var systemSid = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var everyoneSid = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var authUsersSid = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
        var builtinUsersSid = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);

        Assert.Contains(regras, r => r.IdentityReference.Equals(networkSid) && r.AccessControlType == AccessControlType.Deny);
        Assert.Contains(regras, r => r.IdentityReference.Equals(systemSid) && r.AccessControlType == AccessControlType.Allow);
        Assert.Contains(regras, r => r.IdentityReference.Equals(sidProprietario) && r.AccessControlType == AccessControlType.Allow);
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(everyoneSid));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(authUsersSid));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(builtinUsersSid));
    }

    [Fact]
    public void ConfiguracaoDeclarativaServicoEBandeja_GeraEspecificacaoSemAlterarHost()
    {
        var configServico = ConfiguracaoInstalacaoServicoWindows.Padrao;
        Assert.Equal("NotebookBot", configServico.NomeServico);
        Assert.Equal(TipoInicializacaoServicoWindows.AutomaticaPreLogin, configServico.TipoInicializacao);
        Assert.True(configServico.OperacaoPreLogin);
        Assert.True(configServico.AtivoComSessaoBloqueada);
        Assert.True(configServico.PoliticaRecuperacao.AplicarEmFalhasNaoCrash);
        Assert.Equal(3, configServico.PoliticaRecuperacao.Passos.Count);

        var comandos = configServico.GerarEspecificacaoComandosSc(@"C:\Program Files\Notebook Bot\NotebookBot.Service.exe");
        Assert.Contains("start= auto", comandos.ComandoCriacao, StringComparison.Ordinal);
        Assert.Contains("LocalSystem", comandos.ComandoCriacao, StringComparison.Ordinal);
        Assert.Contains("restart/5000/restart/15000/restart/60000", comandos.ComandoRecuperacao, StringComparison.Ordinal);
        Assert.Contains("failureflag \"NotebookBot\" 1", comandos.ComandoFlagFalha, StringComparison.Ordinal);

        var configBandeja = DefinicaoInicializacaoBandeja.Padrao;
        var logon = configBandeja.GerarEspecificacao(@"C:\Program Files\Notebook Bot\NotebookBot.Tray.exe");
        Assert.Equal(@"HKCU\Software\Microsoft\Windows\CurrentVersion\Run", logon.ChaveRegistroUsuario);
        Assert.Contains("--bandeja", logon.LinhaComando, StringComparison.Ordinal);
    }

    [Fact]
    public void SanitizadorLogSeguro_OcultaTokensSegredosSidsEQuebrasDeLinha()
    {
        var entrada = "Erro ao validar token=segredo123 e 123456789:AABBCCDDEEFFGGHHIIJJ e Bearer abc.def\r\nforjado";
        var limpo = SanitizadorLogSeguro.SanitizarTexto(entrada);

        Assert.DoesNotContain("segredo123", limpo, StringComparison.Ordinal);
        Assert.DoesNotContain("AABBCCDDEEFFGGHHIIJJ", limpo, StringComparison.Ordinal);
        Assert.DoesNotContain("abc.def", limpo, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', limpo);
        Assert.DoesNotContain('\n', limpo);

        var sidMascarado = SanitizadorLogSeguro.MascararSid("S-1-5-21-1111111111-2222222222-3333333333-1001");
        Assert.DoesNotContain("1111111111", sidMascarado, StringComparison.Ordinal);
        Assert.StartsWith("S-...-", sidMascarado, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EnquadramentoIpc_DesserializarPayload_PayloadMalformadoOuAusenteDeveLancarInvalidDataException()
    {
        var payloadTipoErrado = JsonSerializer.SerializeToElement("texto-invalido", EnquadramentoIpc.OpcoesJson);
        var envelopeTipoErrado = new EnvelopeIpc(1, TipoMensagemIpc.Ping, Guid.NewGuid(), BaseUtc, payloadTipoErrado);

        var payloadCampoErrado = JsonSerializer.SerializeToElement(new { sequencia = "nao-numero" }, EnquadramentoIpc.OpcoesJson);
        var envelopeCampoErrado = new EnvelopeIpc(1, TipoMensagemIpc.Ping, Guid.NewGuid(), BaseUtc, payloadCampoErrado);

        var payloadNulo = JsonSerializer.SerializeToElement<object?>(null, EnquadramentoIpc.OpcoesJson);
        var envelopeNulo = new EnvelopeIpc(1, TipoMensagemIpc.Ping, Guid.NewGuid(), BaseUtc, payloadNulo);

        var envelopeIndefinido = new EnvelopeIpc(1, TipoMensagemIpc.Ping, Guid.NewGuid(), BaseUtc, default);

        Assert.Throws<InvalidDataException>(() => EnquadramentoIpc.DesserializarPayload<PingIpc>(envelopeTipoErrado));
        Assert.Throws<InvalidDataException>(() => EnquadramentoIpc.DesserializarPayload<PingIpc>(envelopeCampoErrado));
        Assert.Throws<InvalidDataException>(() => EnquadramentoIpc.DesserializarPayload<PingIpc>(envelopeNulo));
        Assert.Throws<InvalidDataException>(() => EnquadramentoIpc.DesserializarPayload<PingIpc>(envelopeIndefinido));

        var jsonSemPayload = """{"versaoProtocolo":1,"tipo":3,"correlacaoId":"00000000-0000-0000-0000-000000000001","enviadoEmUtc":"2026-12-13T14:00:00Z"}""";
        var bytesJson = Encoding.UTF8.GetBytes(jsonSemPayload);
        using var stream = new MemoryStream();
        stream.Write(BitConverter.GetBytes(bytesJson.Length));
        stream.Write(bytesJson);
        stream.Position = 0;

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            EnquadramentoIpc.LerEnvelopeAsync(
                stream,
                ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
                TimeSpan.FromSeconds(1),
                CancellationToken.None));
    }

    [Fact]
    public async Task CanalBidirecionalIpc_ErroProtocoloNoLoop_DisposeAsyncNaoRelancaEExecutaLimpeza()
    {
        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.Ping,
            new PingIpc(1, BaseUtc),
            BaseUtc);
        var quadro = EnquadramentoIpc.SerializarEnvelope(envelope, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes);
        using var stream = new MemoryStream(quadro);

        var canal = new CanalBidirecionalIpc(
            stream,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => throw new InvalidDataException("Payload inválido simulado após handshake."));

        var tarefaLeitura = canal.IniciarLeituraAsync(CancellationToken.None);
        await Assert.ThrowsAsync<InvalidDataException>(() => tarefaLeitura);

        // DisposeAsync não deve relançar InvalidDataException esperada no loop e deve marcar canal descartado.
        await canal.DisposeAsync();
        Assert.False(canal.EstaAtivo);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => canal.EnviarAsync(envelope, CancellationToken.None));
    }

    [Fact]
    public async Task CanalBidirecionalIpc_FalhaInesperadaNoLoop_NaoEngolidaNoDisposeAsync()
    {
        var envelope = EnquadramentoIpc.CriarEnvelope(
            TipoMensagemIpc.Ping,
            new PingIpc(1, BaseUtc),
            BaseUtc);
        var quadro = EnquadramentoIpc.SerializarEnvelope(envelope, ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes);
        using var stream = new MemoryStream(quadro);

        var canal = new CanalBidirecionalIpc(
            stream,
            ProtocoloIpc.TamanhoMaximoMensagemPadraoBytes,
            PoliticaTimeoutIpc.Padrao,
            (_, _) => throw new ArgumentException("Falha inesperada simulada no handler."));

        var tarefaLeitura = canal.IniciarLeituraAsync(CancellationToken.None);
        await Assert.ThrowsAsync<ArgumentException>(() => tarefaLeitura);

        await Assert.ThrowsAsync<ArgumentException>(async () => await canal.DisposeAsync());
        Assert.False(canal.EstaAtivo);
    }
}
