using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using NotebookBot.Core.Ipc;
using NotebookBot.Core.Seguranca;
using Xunit;

namespace NotebookBot.Tests;

public sealed class EscritorArquivoAtomicoRestritoTests : IDisposable
{
    private readonly string _diretorioTemporario;

    public EscritorArquivoAtomicoRestritoTests()
    {
        _diretorioTemporario = Path.Combine(
            Path.GetTempPath(),
            $"NotebookBot.EscritorAtomico.Test.{Guid.NewGuid():N}");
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
    public void EscreverTexto_SubstituiArquivoAtomicamenteEAplicaAclRestritaNoDiretorioEArquivo()
    {
        var pasta = Path.Combine(_diretorioTemporario, "sync-texto");
        var destino = Path.Combine(pasta, "estado.json");

        EscritorArquivoAtomicoRestrito.EscreverTexto(
            destino,
            "{\"versao\":1}",
            new OpcoesEscritaAtomicaRestrita
            {
                UsarWriteThrough = true,
                ForcarFlushEmDisco = true,
                AplicarAclAntesDeMover = true,
                AplicarAclAposMover = true,
                LimparTemporarioEmCasoDeFalha = true
            });

        Assert.Equal("{\"versao\":1}", File.ReadAllText(destino));

        EscritorArquivoAtomicoRestrito.EscreverTexto(
            destino,
            "{\"versao\":2}",
            new OpcoesEscritaAtomicaRestrita
            {
                UsarWriteThrough = false,
                ForcarFlushEmDisco = false,
                AplicarAclAntesDeMover = true,
                AplicarAclAposMover = true,
                LimparTemporarioEmCasoDeFalha = true
            });

        Assert.Equal("{\"versao\":2}", File.ReadAllText(destino));
        Assert.Empty(Directory.GetFiles(pasta, "*.tmp"));

        var aclDiretorio = new DirectoryInfo(pasta).GetAccessControl();
        var aclArquivo = new FileInfo(destino).GetAccessControl();
        Assert.True(aclDiretorio.AreAccessRulesProtected);
        Assert.True(aclArquivo.AreAccessRulesProtected);
        ValidarRegrasRestritas(aclDiretorio);
        ValidarRegrasRestritas(aclArquivo);
    }

    [Fact]
    public void EscreverBytes_ComWriteThroughEFlushEmDisco_SubstituiConteudoBinario()
    {
        var pasta = Path.Combine(_diretorioTemporario, "sync-bytes");
        var destino = Path.Combine(pasta, "dados.bin");
        var payloadInicial = new byte[] { 0x01, 0x02, 0x03, 0x04 };
        var payloadAtualizado = new byte[] { 0x10, 0x20, 0x30, 0x40, 0x50 };

        var opcoes = new OpcoesEscritaAtomicaRestrita
        {
            UsarWriteThrough = true,
            ForcarFlushEmDisco = true,
            AplicarAclAntesDeMover = true,
            AplicarAclAposMover = true,
            LimparTemporarioEmCasoDeFalha = true
        };

        EscritorArquivoAtomicoRestrito.EscreverBytes(destino, payloadInicial, opcoes);
        Assert.Equal(payloadInicial, File.ReadAllBytes(destino));

        EscritorArquivoAtomicoRestrito.EscreverBytes(destino, payloadAtualizado, opcoes);
        Assert.Equal(payloadAtualizado, File.ReadAllBytes(destino));
        Assert.Empty(Directory.GetFiles(pasta, "*.tmp"));
    }

    [Fact]
    public async Task EscreverTextoAsync_ComFormatoTemporarioCustomizado_SubstituiArquivoESemSobras()
    {
        var pasta = Path.Combine(_diretorioTemporario, "async-texto");
        var destino = Path.Combine(pasta, "offsets.json");
        var opcoes = new OpcoesEscritaAtomicaRestrita
        {
            UsarWriteThrough = false,
            ForcarFlushEmDisco = false,
            AplicarAclAntesDeMover = true,
            AplicarAclAposMover = true,
            LimparTemporarioEmCasoDeFalha = true,
            GerarCaminhoTemporario = OpcoesEscritaAtomicaRestrita.FormatoTemporarioNoMesmoDiretorio(".tmp-offsets-", ".json")
        };

        await EscritorArquivoAtomicoRestrito.EscreverTextoAsync(destino, "{\"offset\":10}", opcoes);
        await EscritorArquivoAtomicoRestrito.EscreverTextoAsync(destino, "{\"offset\":42}", opcoes);

        Assert.Equal("{\"offset\":42}", await File.ReadAllTextAsync(destino));
        Assert.Empty(Directory.GetFiles(pasta, ".tmp-offsets-*.json"));
    }

    [Fact]
    public async Task EscreverBytesAsync_ComFlushEmDiscoSemWriteThrough_SubstituiArquivoESemSobras()
    {
        var pasta = Path.Combine(_diretorioTemporario, "async-bytes-flush");
        var destino = Path.Combine(pasta, "estado-modos-energia.json");
        var bytes1 = Encoding.UTF8.GetBytes("{\"ativo\":false}");
        var bytes2 = Encoding.UTF8.GetBytes("{\"ativo\":true}");
        var opcoes = new OpcoesEscritaAtomicaRestrita
        {
            UsarWriteThrough = false,
            ForcarFlushEmDisco = true,
            AplicarAclAntesDeMover = true,
            AplicarAclAposMover = true,
            LimparTemporarioEmCasoDeFalha = true,
            GerarCaminhoTemporario = OpcoesEscritaAtomicaRestrita.FormatoTemporarioNoMesmoDiretorio(".tmp-modos-energia-", ".json")
        };

        await EscritorArquivoAtomicoRestrito.EscreverBytesAsync(destino, bytes1, opcoes);
        await EscritorArquivoAtomicoRestrito.EscreverBytesAsync(destino, bytes2, opcoes);

        Assert.Equal(bytes2, await File.ReadAllBytesAsync(destino));
        Assert.Empty(Directory.GetFiles(pasta, ".tmp-modos-energia-*.json"));
    }

    [Fact]
    public void EscreverTexto_RespeitaOrdemDeOperacoesEAplicarAclAposMoverFalso()
    {
        var pasta = Path.Combine(_diretorioTemporario, "ordem-acl");
        var destino = Path.Combine(pasta, "config-historico.json");
        var eventos = new List<string>();
        var sidEsperado = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        SecurityIdentifier? sidRecebidoDiretorio = null;
        SecurityIdentifier? sidRecebidoArquivo = null;

        var operacoes = new OperacoesSistemaArquivosEscritaAtomica(
            GarantirDiretorioRestrito: (dir, sid) =>
            {
                Directory.CreateDirectory(dir);
                sidRecebidoDiretorio = sid;
                eventos.Add($"dir:{dir}");
            },
            AplicarAclArquivoRestrito: (caminho, sid) =>
            {
                sidRecebidoArquivo = sid;
                eventos.Add(caminho == destino ? "acl:destino" : "acl:temporario");
            },
            MoverArquivo: (origem, alvo, sobrescrever) =>
            {
                Assert.True(sobrescrever);
                Assert.EndsWith(".tmp", origem, StringComparison.Ordinal);
                eventos.Add("move");
                File.Move(origem, alvo, sobrescrever);
            });

        EscritorArquivoAtomicoRestrito.EscreverTexto(
            destino,
            "{\"tarifa\":1.0}",
            new OpcoesEscritaAtomicaRestrita
            {
                SidCriador = sidEsperado,
                UsarWriteThrough = true,
                ForcarFlushEmDisco = true,
                AplicarAclAntesDeMover = true,
                AplicarAclAposMover = false,
                LimparTemporarioEmCasoDeFalha = true
            },
            operacoes);

        Assert.Equal(sidEsperado, sidRecebidoDiretorio);
        Assert.Equal(sidEsperado, sidRecebidoArquivo);
        Assert.Equal([$"dir:{pasta}", "acl:temporario", "move"], eventos);
        Assert.Equal("{\"tarifa\":1.0}", File.ReadAllText(destino));
    }

    [Fact]
    public void EscreverTexto_QuandoMoveFalhaComLimpezaAtiva_RemoveTemporarioEPreservaDestinoAnterior()
    {
        var pasta = Path.Combine(_diretorioTemporario, "falha-limpa-sync");
        Directory.CreateDirectory(pasta);
        var destino = Path.Combine(pasta, "estado.json");
        File.WriteAllText(destino, "{\"versao\":\"anterior\"}");

        string? caminhoTempGerado = null;
        var operacoes = new OperacoesSistemaArquivosEscritaAtomica(
            GarantirDiretorioRestrito: (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: (caminho, _) => caminhoTempGerado = caminho,
            MoverArquivo: (_, _, _) => throw new IOException("Falha simulada no File.Move"));

        Assert.Throws<IOException>(() =>
            EscritorArquivoAtomicoRestrito.EscreverTexto(
                destino,
                "{\"versao\":\"novo\"}",
                new OpcoesEscritaAtomicaRestrita
                {
                    UsarWriteThrough = true,
                    ForcarFlushEmDisco = true,
                    AplicarAclAntesDeMover = true,
                    AplicarAclAposMover = true,
                    LimparTemporarioEmCasoDeFalha = true
                },
                operacoes));

        Assert.NotNull(caminhoTempGerado);
        Assert.False(File.Exists(caminhoTempGerado));
        Assert.Equal("{\"versao\":\"anterior\"}", File.ReadAllText(destino));
    }

    [Fact]
    public async Task EscreverBytesAsync_QuandoAclFalhaComLimpezaAtiva_RemoveTemporarioEPreservaDestinoAnterior()
    {
        var pasta = Path.Combine(_diretorioTemporario, "falha-limpa-async");
        Directory.CreateDirectory(pasta);
        var destino = Path.Combine(pasta, "telegram-token.dpapi");
        var original = new byte[] { 1, 2, 3 };
        await File.WriteAllBytesAsync(destino, original);

        string? caminhoTempGerado = null;
        var operacoes = new OperacoesSistemaArquivosEscritaAtomica(
            GarantirDiretorioRestrito: (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: (caminho, _) =>
            {
                caminhoTempGerado = caminho;
                throw new UnauthorizedAccessException("Falha simulada de ACL");
            },
            MoverArquivo: File.Move);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            EscritorArquivoAtomicoRestrito.EscreverBytesAsync(
                destino,
                [9, 8, 7],
                new OpcoesEscritaAtomicaRestrita
                {
                    UsarWriteThrough = false,
                    ForcarFlushEmDisco = false,
                    AplicarAclAntesDeMover = true,
                    AplicarAclAposMover = true,
                    LimparTemporarioEmCasoDeFalha = true,
                    GerarCaminhoTemporario = OpcoesEscritaAtomicaRestrita.FormatoTemporarioNoMesmoDiretorio(".tmp-", ".dpapi")
                },
                operacoes));

        Assert.NotNull(caminhoTempGerado);
        Assert.False(File.Exists(caminhoTempGerado));
        Assert.Equal(original, await File.ReadAllBytesAsync(destino));
    }

    [Fact]
    public void EscreverTexto_QuandoLimparTemporarioDesativado_PreservaSemanticaSemFinallyCleanup()
    {
        var pasta = Path.Combine(_diretorioTemporario, "falha-sem-limpeza");
        Directory.CreateDirectory(pasta);
        var destino = Path.Combine(pasta, "estado.json");

        string? caminhoTempGerado = null;
        var operacoes = new OperacoesSistemaArquivosEscritaAtomica(
            GarantirDiretorioRestrito: (dir, _) => Directory.CreateDirectory(dir),
            AplicarAclArquivoRestrito: (caminho, _) => caminhoTempGerado = caminho,
            MoverArquivo: (_, _, _) => throw new IOException("Falha simulada"));

        Assert.Throws<IOException>(() =>
            EscritorArquivoAtomicoRestrito.EscreverTexto(
                destino,
                "{\"ok\":true}",
                new OpcoesEscritaAtomicaRestrita
                {
                    UsarWriteThrough = false,
                    ForcarFlushEmDisco = false,
                    AplicarAclAntesDeMover = true,
                    AplicarAclAposMover = true,
                    LimparTemporarioEmCasoDeFalha = false
                },
                operacoes));

        Assert.NotNull(caminhoTempGerado);
        Assert.True(File.Exists(caminhoTempGerado));
    }

    private static void ValidarRegrasRestritas(FileSystemSecurity seguranca)
    {
        var sidSystem = FabricaAclPipeWindows.ObterSidLocalSystem();
        var sidUsuarioAtual = FabricaAclPipeWindows.ObterSidUsuarioAtual();
        var sidEveryone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var sidUsers = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null);
        var sidAuthenticated = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

        var regras = seguranca.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .ToArray();

        Assert.NotEmpty(regras);
        Assert.Contains(regras, r => r.IdentityReference.Equals(sidSystem));
        Assert.Contains(regras, r => r.IdentityReference.Equals(sidUsuarioAtual));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(sidEveryone));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(sidUsers));
        Assert.DoesNotContain(regras, r => r.IdentityReference.Equals(sidAuthenticated));
    }
}
