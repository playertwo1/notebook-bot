using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram.Painel;
using Xunit;

namespace NotebookBot.Tests;

public sealed class EscritorArquivoAtomicoRestritoTests : IDisposable
{
    private readonly string _diretorioBase;

    public EscritorArquivoAtomicoRestritoTests()
    {
        _diretorioBase = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.EscritorAtomico.Test.{Guid.NewGuid():N}");
        Directory.CreateDirectory(_diretorioBase);
    }

    public void Dispose()
    {
        if (Directory.Exists(_diretorioBase))
        {
            Directory.Delete(_diretorioBase, recursive: true);
        }
    }

    [Fact]
    public void GravarAtomicamente_Bytes_CriaDiretorioGravaConteudoAplicaAclRestritaESemTemporarios()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "subpasta", "binario");
        var caminhoArquivo = Path.Combine(diretorioDestino, "segredo.bin");
        byte[] payload = [0x00, 0x01, 0x02, 0x7F, 0x80, 0xFE, 0xFF];

        EscritorArquivoAtomicoRestrito.GravarAtomicamente(caminhoArquivo, payload);

        Assert.True(Directory.Exists(diretorioDestino));
        Assert.True(File.Exists(caminhoArquivo));
        Assert.Equal(payload, File.ReadAllBytes(caminhoArquivo));
        Assert.Empty(Directory.GetFiles(diretorioDestino, "*.tmp"));

        ValidarAclRestrita(new DirectoryInfo(diretorioDestino).GetAccessControl());
        ValidarAclRestrita(new FileInfo(caminhoArquivo).GetAccessControl());
    }

    [Fact]
    public void GravarAtomicamente_TextoUtf8_SobrescreveAtomicamenteSemBomEPreservaAclRestrita()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "texto-sync");
        var caminhoArquivo = Path.Combine(diretorioDestino, "estado.json");

        EscritorArquivoAtomicoRestrito.GravarAtomicamente(caminhoArquivo, "{\"versao\":1,\"nota\":\"inicial\"}");
        EscritorArquivoAtomicoRestrito.GravarAtomicamente(caminhoArquivo, "{\"versao\":2,\"nota\":\"atualização\"}");

        var bytes = File.ReadAllBytes(caminhoArquivo);
        Assert.False(bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF);
        Assert.Equal("{\"versao\":2,\"nota\":\"atualização\"}", Encoding.UTF8.GetString(bytes));
        Assert.Empty(Directory.GetFiles(diretorioDestino, "*.tmp"));

        ValidarAclRestrita(new DirectoryInfo(diretorioDestino).GetAccessControl());
        ValidarAclRestrita(new FileInfo(caminhoArquivo).GetAccessControl());
    }

    [Fact]
    public async Task GravarAtomicamenteAsync_BytesETexto_GravaSobrescreveAplicaAclRestritaESemTemporarios()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "async");
        var caminhoBinario = Path.Combine(diretorioDestino, "dados.dpapi");
        var caminhoJson = Path.Combine(diretorioDestino, "dados.json");
        byte[] payload = [0x10, 0x20, 0x30, 0x40];

        await EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(caminhoBinario, payload);
        await EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(caminhoJson, "{\"ok\":false}");
        await EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(caminhoJson, "{\"ok\":true,\"texto\":\"ação\"}");

        Assert.Equal(payload, await File.ReadAllBytesAsync(caminhoBinario));
        Assert.Equal("{\"ok\":true,\"texto\":\"ação\"}", await File.ReadAllTextAsync(caminhoJson, Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(diretorioDestino, "*.tmp"));

        ValidarAclRestrita(new DirectoryInfo(diretorioDestino).GetAccessControl());
        ValidarAclRestrita(new FileInfo(caminhoBinario).GetAccessControl());
        ValidarAclRestrita(new FileInfo(caminhoJson).GetAccessControl());
    }

    [Fact]
    public async Task GravarAtomicamenteAsync_CanceladoAntesDeEscrever_LancaOperationCanceledSemCriarArquivoOuTemporario()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "cancelado");
        var caminhoArquivo = Path.Combine(diretorioDestino, "nao-criado.json");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(caminhoArquivo, "{}", cancellationToken: cts.Token));

        Assert.False(File.Exists(caminhoArquivo));
        Assert.False(Directory.Exists(diretorioDestino));
    }

    [Fact]
    public void GravarAtomicamente_FalhaAoSubstituirDestinoInvalido_RemoveTemporarioNoFinally()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "falha-sync");
        var caminhoBloqueado = Path.Combine(diretorioDestino, "destino-eh-diretorio");
        Directory.CreateDirectory(caminhoBloqueado);

        Assert.ThrowsAny<Exception>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamente(caminhoBloqueado, "{\"teste\":true}"));

        Assert.Empty(Directory.GetFiles(diretorioDestino, "*.tmp"));
    }

    [Fact]
    public async Task GravarAtomicamenteAsync_FalhaAoSubstituirDestinoInvalido_RemoveTemporarioNoFinally()
    {
        var diretorioDestino = Path.Combine(_diretorioBase, "falha-async");
        var caminhoBloqueado = Path.Combine(diretorioDestino, "destino-eh-diretorio");
        Directory.CreateDirectory(caminhoBloqueado);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(caminhoBloqueado, "{\"teste\":true}"));

        Assert.Empty(Directory.GetFiles(diretorioDestino, "*.tmp"));
    }

    [Fact]
    public async Task GravarAtomicamente_ArgumentosInvalidos_LancaExcecao()
    {
        Assert.Throws<ArgumentException>(() => EscritorArquivoAtomicoRestrito.GravarAtomicamente("   ", "{}"));
        Assert.Throws<ArgumentNullException>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamente(Path.Combine(_diretorioBase, "a.json"), (string)null!));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync("   ", "{}"));
        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            EscritorArquivoAtomicoRestrito.GravarAtomicamenteAsync(Path.Combine(_diretorioBase, "a.json"), (string)null!));
    }

    [Fact]
    public async Task RepositorioPainelTelegram_GravaComAclRestritaNoDiretorioENoArquivo()
    {
        var diretorioPainel = Path.Combine(_diretorioBase, "painel-acl");
        var repo = new RepositorioPainelTelegram(diretorioPainel);

        await repo.DefinirMensagemIdAsync(4242, 1001);
        await repo.DefinirMenuAsync(4242, MenuPainelTelegram.Energia);

        Assert.True(File.Exists(repo.CaminhoArquivo));
        Assert.Equal(1001, await repo.ObterMensagemIdAsync(4242));
        Assert.Equal(MenuPainelTelegram.Energia, await repo.ObterMenuAsync(4242));
        Assert.Empty(Directory.GetFiles(diretorioPainel, "*.tmp"));

        ValidarAclRestrita(new DirectoryInfo(diretorioPainel).GetAccessControl());
        ValidarAclRestrita(new FileInfo(repo.CaminhoArquivo).GetAccessControl());
    }

    [Fact]
    public void RepositorioConfiguracaoHistorico_SobrescreveMantendoAclRestritaNoArquivoFinal()
    {
        var diretorioHistorico = Path.Combine(_diretorioBase, "historico-acl");
        var caminhoArquivo = RepositorioConfiguracaoHistorico.CaminhoArquivo(diretorioHistorico);

        RepositorioConfiguracaoHistorico.Salvar(diretorioHistorico, OpcoesHistorico.Padrao with { TarifaKwhReais = 0.85m });
        RepositorioConfiguracaoHistorico.Salvar(diretorioHistorico, OpcoesHistorico.Padrao with { TarifaKwhReais = 1.15m });

        var carregado = RepositorioConfiguracaoHistorico.Carregar(diretorioHistorico);
        Assert.Equal(1.15m, carregado.TarifaKwhReais);
        Assert.Empty(Directory.GetFiles(diretorioHistorico, "*.tmp"));

        ValidarAclRestrita(new DirectoryInfo(diretorioHistorico).GetAccessControl());
        ValidarAclRestrita(new FileInfo(caminhoArquivo).GetAccessControl());
    }

    private static void ValidarAclRestrita(FileSystemSecurity seguranca)
    {
        Assert.True(seguranca.AreAccessRulesProtected);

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
