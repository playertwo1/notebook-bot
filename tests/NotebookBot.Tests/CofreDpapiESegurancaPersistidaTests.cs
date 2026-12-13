using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Service;
using NotebookBot.Tray;
using Xunit;

namespace NotebookBot.Tests;

public sealed class CofreDpapiESegurancaPersistidaTests : IDisposable
{
    private readonly string _diretorioTemporario;

    public CofreDpapiESegurancaPersistidaTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.N2.Test.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_diretorioTemporario);
    }

    public void Dispose()
    {
        if (Directory.Exists(_diretorioTemporario))
        {
            Directory.Delete(_diretorioTemporario, recursive: true);
        }
    }

    [Fact]
    public async Task CofreDpapi_SalvaEDecifraTokenEmContextoServico_SemTextoPuroNemPermissoesAmplamenteAbertas()
    {
        const string tokenSintetico = "123456789:AAFakeTokenParaTesteLocalSegurancaN2";
        var pastaCofre = Path.Combine(_diretorioTemporario, "cofre");
        var cofre = new CofreCredenciaisDpapi(pastaCofre, DataProtectionScope.LocalMachine);

        Assert.False(await cofre.PossuiTokenAsync());
        Assert.Equal(DataProtectionScope.LocalMachine, cofre.EscopoDpapi);

        await cofre.SalvarTokenAsync(tokenSintetico);

        Assert.True(await cofre.PossuiTokenAsync());
        Assert.True(File.Exists(cofre.CaminhoArquivoDpapi));

        // Arquivo cifrado nunca contém o token em claro.
        var bytesGravados = await File.ReadAllBytesAsync(cofre.CaminhoArquivoDpapi);
        var conteudoComoUtf8 = Encoding.UTF8.GetString(bytesGravados);
        Assert.DoesNotContain("AAFakeTokenParaTesteLocalSegurancaN2", conteudoComoUtf8, StringComparison.Ordinal);
        Assert.DoesNotContain("123456789:", conteudoComoUtf8, StringComparison.Ordinal);

        // Decifragem retorna o token exato.
        var tokenLido = await cofre.ObterTokenAsync();
        Assert.Equal(tokenSintetico, tokenLido);

        // ToString() nunca expõe segredo.
        Assert.DoesNotContain("AAFakeToken", cofre.ToString(), StringComparison.Ordinal);

        // ACL NTFS restrita sem Everyone / Users / AuthenticatedUsers.
        var aclDiretorio = new DirectoryInfo(pastaCofre).GetAccessControl();
        var aclArquivo = new FileInfo(cofre.CaminhoArquivoDpapi).GetAccessControl();
        Assert.True(aclDiretorio.AreAccessRulesProtected);
        Assert.True(aclArquivo.AreAccessRulesProtected);

        ValidarRegrasRestritas(aclDiretorio);
        ValidarRegrasRestritas(aclArquivo);
    }

    [Fact]
    public async Task CofreDpapi_RejeitaFormatoInvalidoSemExporEntrada()
    {
        var cofre = new CofreCredenciaisDpapi(Path.Combine(_diretorioTemporario, "cofre-invalido"));
        await Assert.ThrowsAsync<ArgumentException>(() => cofre.SalvarTokenAsync("segredo-invalido"));
        Assert.False(await cofre.PossuiTokenAsync());
    }

    [Fact]
    public async Task RepositorioConfiguracaoSegura_CarregadoNosPontosDeEntradaReais_SemConfiarNoCliente()
    {
        var sidAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual().Value;
        var sidSystem = FabricaAclPipeWindows.ObterSidLocalSystem().Value;

        var dirService = Path.Combine(_diretorioTemporario, "service-data");
        var repoService = new RepositorioConfiguracaoSegura(dirService);
        await repoService.SalvarAsync(new ConfiguracaoSegurancaPersistida
        {
            SidProprietarioAutorizado = sidAtual,
            ProprietarioTelegramUserId = 900123456
        });

        var dirTray = Path.Combine(_diretorioTemporario, "tray-data");
        var repoTray = new RepositorioConfiguracaoSegura(dirTray);
        await repoTray.SalvarAsync(new ConfiguracaoSegurancaPersistida
        {
            SidServidorEsperado = sidSystem
        });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AdicionarServicosNotebookBot(opcoes => opcoes.CaminhoDiretorioDados = dirService);
        using var serviceProvider = services.BuildServiceProvider();

        var opcoesService = serviceProvider.GetRequiredService<OpcoesIpcServidor>();
        Assert.True(opcoesService.EstaConfigurado);
        Assert.Equal(sidAtual, opcoesService.SidProprietarioAutorizado);

        using var trayProvider = ConfiguracaoBandejaNotebookBot.ConstruirProvedorServicos(
            opcoes => opcoes.CaminhoDiretorioDados = dirTray);
        var opcoesTray = trayProvider.GetRequiredService<OpcoesIpcCliente>();
        Assert.True(opcoesTray.EstaConfigurado);
        Assert.Equal(sidSystem, opcoesTray.SidServidorEsperado);

        // Diretório inexistente continua falhando fechado sem criar arquivos no host.
        var dirInexistente = Path.Combine(_diretorioTemporario, "nao-existe");
        var servicesSemConfig = new ServiceCollection();
        servicesSemConfig.AddLogging();
        servicesSemConfig.AdicionarServicosNotebookBot(opcoes => opcoes.CaminhoDiretorioDados = dirInexistente);
        using var providerSemConfig = servicesSemConfig.BuildServiceProvider();

        Assert.False(providerSemConfig.GetRequiredService<OpcoesIpcServidor>().EstaConfigurado);
        Assert.False(Directory.Exists(dirInexistente));
    }

    private static void ValidarRegrasRestritas(FileSystemSecurity seguranca)
    {
        var regras = seguranca
            .GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var authenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(everyone));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(users));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(authenticatedUsers));
        Assert.Contains(regras, r =>
            r.IdentityReference.Equals(FabricaAclPipeWindows.ObterSidLocalSystem())
            && r.AccessControlType == AccessControlType.Allow);
    }
}
