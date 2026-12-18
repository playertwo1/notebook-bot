using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using NotebookBot.Core.Historico;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using NotebookBot.Core.Telegram.Painel;
using Xunit;

namespace NotebookBot.Tests;

public sealed class ArmazenamentoArquivoJsonAtomicoTests : IDisposable
{
    private readonly string _diretorioTemporario;

    public ArmazenamentoArquivoJsonAtomicoTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.AtomicStorage.Test.{Guid.NewGuid():N}");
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
    public void EscreverBytesAtomicamente_AplicaAclsNaOrdemCorreta_EPropagaSidCriador()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "ordem-sync");
        var destino = Path.Combine(diretorio, "estado.json");
        var sidEsperado = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var eventos = new List<string>();
        string? temporarioCapturado = null;

        var operacoes = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: (dir, sid) =>
            {
                Assert.Equal(diretorio, dir);
                Assert.Equal(sidEsperado, sid);
                Directory.CreateDirectory(dir);
                eventos.Add("dir-acl");
            },
            AplicarAclArquivoRestrito: (caminho, sid) =>
            {
                Assert.Equal(sidEsperado, sid);
                if (string.Equals(caminho, destino, StringComparison.Ordinal))
                {
                    eventos.Add("post-move-acl");
                }
                else
                {
                    temporarioCapturado = caminho;
                    Assert.True(File.Exists(caminho));
                    eventos.Add("pre-move-acl");
                }
            },
            MoverArquivo: (origem, alvo) =>
            {
                Assert.Equal(temporarioCapturado, origem);
                Assert.Equal(destino, alvo);
                File.Move(origem, alvo, overwrite: true);
                eventos.Add("move");
            },
            EscreverFluxo: static (fluxo, dados) => fluxo.Write(dados),
            EscreverFluxoAsync: static (fluxo, dados, ct) => fluxo.WriteAsync(dados, ct));

        var bytes = Encoding.UTF8.GetBytes("{\"ok\":true}");
        ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamente(destino, bytes, sidEsperado, operacoes);

        Assert.Equal(["dir-acl", "pre-move-acl", "move", "post-move-acl"], eventos);
        Assert.Equal("{\"ok\":true}", File.ReadAllText(destino, Encoding.UTF8));
        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
    }

    [Fact]
    public async Task EscreverBytesAtomicamenteAsync_AplicaAclsNaOrdemCorreta_EPropagaSidCriador()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "ordem-async");
        var destino = Path.Combine(diretorio, "estado.bin");
        var sidEsperado = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var eventos = new List<string>();
        string? temporarioCapturado = null;

        var operacoes = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: (dir, sid) =>
            {
                Assert.Equal(diretorio, dir);
                Assert.Equal(sidEsperado, sid);
                Directory.CreateDirectory(dir);
                eventos.Add("dir-acl");
            },
            AplicarAclArquivoRestrito: (caminho, sid) =>
            {
                Assert.Equal(sidEsperado, sid);
                if (string.Equals(caminho, destino, StringComparison.Ordinal))
                {
                    eventos.Add("post-move-acl");
                }
                else
                {
                    temporarioCapturado = caminho;
                    Assert.True(File.Exists(caminho));
                    eventos.Add("pre-move-acl");
                }
            },
            MoverArquivo: (origem, alvo) =>
            {
                Assert.Equal(temporarioCapturado, origem);
                Assert.Equal(destino, alvo);
                File.Move(origem, alvo, overwrite: true);
                eventos.Add("move");
            },
            EscreverFluxo: static (fluxo, dados) => fluxo.Write(dados),
            EscreverFluxoAsync: static (fluxo, dados, ct) => fluxo.WriteAsync(dados, ct));

        var bytes = new byte[] { 1, 2, 3, 4, 5 };
        await ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamenteAsync(destino, bytes, sidEsperado, operacoes);

        Assert.Equal(["dir-acl", "pre-move-acl", "move", "post-move-acl"], eventos);
        Assert.Equal(bytes, await File.ReadAllBytesAsync(destino));
        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
    }

    [Fact]
    public void EscreverBytesAtomicamente_LimpaTemporarioEmFinally_QuandoEscritaOuMoveFalha()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "falha-sync");
        Directory.CreateDirectory(diretorio);
        var destino = Path.Combine(diretorio, "estado.json");
        File.WriteAllText(destino, "{\"anterior\":1}", Encoding.UTF8);

        var falhaNaEscrita = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: static (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: static (_, _) => { },
            MoverArquivo: static (origem, alvo) => File.Move(origem, alvo, overwrite: true),
            EscreverFluxo: static (_, _) => throw new IOException("Falha simulada de disco na escrita."),
            EscreverFluxoAsync: static (_, _, _) => ValueTask.FromException(new IOException("Falha simulada.")));

        Assert.Throws<IOException>(() =>
            ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamente(
                destino,
                Encoding.UTF8.GetBytes("{\"novo\":2}"),
                sidCriador: null,
                falhaNaEscrita));

        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
        Assert.Equal("{\"anterior\":1}", File.ReadAllText(destino, Encoding.UTF8));

        var falhaNoMove = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: static (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: static (_, _) => { },
            MoverArquivo: static (_, _) => throw new IOException("Falha simulada ao mover."),
            EscreverFluxo: static (fluxo, dados) => fluxo.Write(dados),
            EscreverFluxoAsync: static (fluxo, dados, ct) => fluxo.WriteAsync(dados, ct));

        Assert.Throws<IOException>(() =>
            ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamente(
                destino,
                Encoding.UTF8.GetBytes("{\"novo\":3}"),
                sidCriador: null,
                falhaNoMove));

        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
        Assert.Equal("{\"anterior\":1}", File.ReadAllText(destino, Encoding.UTF8));
    }

    [Fact]
    public async Task EscreverBytesAtomicamenteAsync_LimpaTemporarioEmFinally_QuandoEscritaOuAclFalha()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "falha-async");
        Directory.CreateDirectory(diretorio);
        var destino = Path.Combine(diretorio, "estado.json");
        await File.WriteAllTextAsync(destino, "{\"anterior\":1}", Encoding.UTF8);

        var falhaNaEscritaAsync = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: static (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: static (_, _) => { },
            MoverArquivo: static (origem, alvo) => File.Move(origem, alvo, overwrite: true),
            EscreverFluxo: static (fluxo, dados) => fluxo.Write(dados),
            EscreverFluxoAsync: static (_, _, _) => ValueTask.FromException(new IOException("Falha assíncrona simulada.")));

        await Assert.ThrowsAsync<IOException>(() =>
            ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamenteAsync(
                destino,
                Encoding.UTF8.GetBytes("{\"novo\":2}"),
                sidCriador: null,
                falhaNaEscritaAsync));

        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
        Assert.Equal("{\"anterior\":1}", await File.ReadAllTextAsync(destino, Encoding.UTF8));

        var falhaNaAclPreMove = new ArmazenamentoArquivoJsonAtomico.OperacoesPersistenciaAtomica(
            GarantirDiretorioRestrito: static (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: static (_, _) => throw new UnauthorizedAccessException("Falha simulada de ACL."),
            MoverArquivo: static (origem, alvo) => File.Move(origem, alvo, overwrite: true),
            EscreverFluxo: static (fluxo, dados) => fluxo.Write(dados),
            EscreverFluxoAsync: static (fluxo, dados, ct) => fluxo.WriteAsync(dados, ct));

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            ArmazenamentoArquivoJsonAtomico.EscreverBytesAtomicamenteAsync(
                destino,
                Encoding.UTF8.GetBytes("{\"novo\":3}"),
                sidCriador: null,
                falhaNaAclPreMove));

        Assert.Empty(Directory.GetFiles(diretorio, "*.tmp"));
        Assert.Equal("{\"anterior\":1}", await File.ReadAllTextAsync(destino, Encoding.UTF8));
    }

    [Fact]
    public void LimparTemporariosOrfaos_RemoveApenasTemporariosDoAlvo()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "orfaos");
        Directory.CreateDirectory(diretorio);
        var alvo = Path.Combine(diretorio, "avisos-estado.json");
        var orfao1 = $"{alvo}.aaa111.tmp";
        var orfao2 = $"{alvo}.bbb222.tmp";
        var outroTemporario = Path.Combine(diretorio, "outro-arquivo.json.ccc333.tmp");

        File.WriteAllText(alvo, "{}");
        File.WriteAllText(orfao1, "parcial");
        File.WriteAllText(orfao2, "parcial");
        File.WriteAllText(outroTemporario, "nao-remover");

        var removidos = ArmazenamentoArquivoJsonAtomico.LimparTemporariosOrfaos(alvo);

        Assert.Equal(2, removidos);
        Assert.False(File.Exists(orfao1));
        Assert.False(File.Exists(orfao2));
        Assert.True(File.Exists(alvo));
        Assert.True(File.Exists(outroTemporario));
    }

    [Fact]
    public void QuarentenarArquivoCorrompido_ResolveColisoesEPodaConformeLimiteRetencao()
    {
        var diretorio = Path.Combine(_diretorioTemporario, "quarentena");
        Directory.CreateDirectory(diretorio);
        var alvo = Path.Combine(diretorio, "avisos-estado.json");
        var instante = new DateTimeOffset(2026, 12, 16, 12, 30, 45, TimeSpan.Zero);

        // Quando arquivo não existe, retorna null.
        Assert.Null(ArmazenamentoArquivoJsonAtomico.QuarentenarArquivoCorrompido(alvo, instante));

        // Colisões no mesmo segundo geram sufixos incrementais (-1, -2) e retenção poda excedentes.
        for (var i = 0; i < 4; i++)
        {
            File.WriteAllText(alvo, $"corrompido-{i}");
            var destino = ArmazenamentoArquivoJsonAtomico.QuarentenarArquivoCorrompido(
                alvo,
                instante,
                maximoQuarentenas: 2);
            Assert.NotNull(destino);
            Assert.False(File.Exists(alvo));
        }

        var restantes = Directory.GetFiles(diretorio, "avisos-estado.corrompido-*.json");
        Assert.Equal(2, restantes.Length);

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            ArmazenamentoArquivoJsonAtomico.QuarentenarArquivoCorrompido(alvo, instante, maximoQuarentenas: 0));
    }

    [Fact]
    public async Task EscritaAtomicaReal_AplicaAclsNtfsRestritasNoPainelEConfiguracaoHistorico()
    {
        // 1. ArmazenamentoArquivoJsonAtomico direto (JSON síncrono)
        var dirDireto = Path.Combine(_diretorioTemporario, "acl-direto");
        var arquivoDireto = Path.Combine(dirDireto, "teste.json");
        ArmazenamentoArquivoJsonAtomico.EscreverJsonAtomicamente(
            arquivoDireto,
            new { Versao = 1, Nome = "ok" },
            new JsonSerializerOptions { WriteIndented = true });

        ValidarAclRestrita(new DirectoryInfo(dirDireto).GetAccessControl());
        ValidarAclRestrita(new FileInfo(arquivoDireto).GetAccessControl());
        Assert.Empty(Directory.GetFiles(dirDireto, "*.tmp"));

        // 2. RepositorioPainelTelegram (anteriormente sem ACLs)
        var dirPainel = Path.Combine(_diretorioTemporario, "acl-painel");
        var repoPainel = new RepositorioPainelTelegram(dirPainel);
        await repoPainel.DefinirMensagemIdAsync(4242, 99);
        Assert.Equal(99, await repoPainel.ObterMensagemIdAsync(4242));

        ValidarAclRestrita(new DirectoryInfo(dirPainel).GetAccessControl());
        ValidarAclRestrita(new FileInfo(repoPainel.CaminhoArquivo).GetAccessControl());
        Assert.Empty(Directory.GetFiles(dirPainel, "*.tmp"));

        // 3. RepositorioConfiguracaoHistorico (anteriormente sem ACL pós-move)
        var dirHistorico = Path.Combine(_diretorioTemporario, "acl-historico");
        RepositorioConfiguracaoHistorico.Salvar(dirHistorico, OpcoesHistorico.Padrao with { TarifaKwhReais = 1.25m });
        var carregado = RepositorioConfiguracaoHistorico.Carregar(dirHistorico);
        Assert.Equal(1.25m, carregado.TarifaKwhReais);

        ValidarAclRestrita(new DirectoryInfo(dirHistorico).GetAccessControl());
        ValidarAclRestrita(new FileInfo(RepositorioConfiguracaoHistorico.CaminhoArquivo(dirHistorico)).GetAccessControl());
        Assert.Empty(Directory.GetFiles(dirHistorico, "*.tmp"));
    }

    [Fact]
    public void TodosOsRepositoriosDoCore_DelegamFileMoveParaArmazenamentoArquivoJsonAtomico()
    {
        var raiz = LocalizarRaizRepositorio();
        var pastaCore = Path.Combine(raiz, "src", "NotebookBot.Core");
        var arquivosComFileMove = Directory
            .EnumerateFiles(pastaCore, "*.cs", SearchOption.AllDirectories)
            .Where(caminho =>
                !caminho.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                && !caminho.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .Where(caminho => File.ReadAllText(caminho).Contains("File.Move(", StringComparison.Ordinal))
            .Select(caminho => Path.GetFileName(caminho)!)
            .ToArray();

        Assert.Equal(["ArmazenamentoArquivoJsonAtomico.cs"], arquivosComFileMove);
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

    private static string LocalizarRaizRepositorio()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NotebookBot.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Não foi possível localizar NotebookBot.sln a partir do diretório de testes.");
    }
}
