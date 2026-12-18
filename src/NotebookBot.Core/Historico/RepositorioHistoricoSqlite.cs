using System.Data;
using System.Globalization;
using System.Threading;
using Microsoft.Data.Sqlite;
using NotebookBot.Core.Seguranca;

namespace NotebookBot.Core.Historico;

/// <summary>
/// Histórico local em SQLite (N7.1 itens 1–3, N7.2): amostras detalhadas, eventos, resumos diários e mensais.
/// Consolidação por dia local encerrado, idempotente; expurgo de detalhes com mais de N dias somente de dias já consolidados.
/// Resumos diários e mensais nunca são removidos (D9). Dia já consolidado é imutável: amostra ou evento tardio é descartado e contado.
/// </summary>
public sealed class RepositorioHistoricoSqlite : IRepositorioHistorico, IDisposable
{
    public const string NomeArquivoPadrao = "historico.db";
    public const int VersaoEsquemaAtual = 3;

    /// <summary>Tolerância para amostra com instante à frente do relógio (ex.: pequeno desvio de NTP).</summary>
    public static readonly TimeSpan TolerenciaFuturoAmostra = TimeSpan.FromMinutes(5);

    /// <summary>Amostra com instante mais antigo que isto em relação ao relógio é descartada.</summary>
    public static readonly TimeSpan IdadeMaximaAmostra = TimeSpan.FromDays(2);

    private const string FormatoDia = "yyyy-MM-dd";

    internal const string SqlVerificarDiaConsolidado =
        "SELECT 1 FROM dias_consolidados WHERE dia = $dia LIMIT 1;";

    internal const string SqlLerDiasConsolidadosIntervalo =
        "SELECT dia FROM dias_consolidados WHERE dia >= $inicio AND dia < $fim;";

    internal static string MontarSqlLerDiasConsolidadosLista(int quantidade)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantidade);
        var parametros = string.Join(", ", Enumerable.Range(0, quantidade).Select(i => $"$d{i}"));
        return $"SELECT dia FROM dias_consolidados WHERE dia IN ({parametros});";
    }

    // Cada posição é a migração da versão (índice + 1). Nunca alterar migrações já publicadas: acrescentar uma nova.
    private static readonly string[] Migracoes =
    [
        """
        CREATE TABLE amostras (
            instante_utc_ms INTEGER NOT NULL,
            metrica INTEGER NOT NULL,
            valor REAL NULL,
            origem INTEGER NOT NULL
        );
        CREATE INDEX ix_amostras_instante ON amostras (instante_utc_ms);
        CREATE INDEX ix_amostras_metrica_instante ON amostras (metrica, instante_utc_ms);

        CREATE TABLE eventos (
            instante_utc_ms INTEGER NOT NULL,
            categoria TEXT NOT NULL,
            descricao TEXT NOT NULL,
            chave TEXT NULL
        );
        CREATE INDEX ix_eventos_instante ON eventos (instante_utc_ms);

        CREATE TABLE resumos_diarios (
            dia TEXT NOT NULL,
            metrica INTEGER NOT NULL,
            minimo REAL NULL,
            media REAL NULL,
            maximo REAL NULL,
            amostras INTEGER NOT NULL,
            origem INTEGER NOT NULL,
            PRIMARY KEY (dia, metrica)
        );

        CREATE TABLE resumos_mensais (
            ano INTEGER NOT NULL,
            mes INTEGER NOT NULL,
            metrica INTEGER NOT NULL,
            minimo REAL NULL,
            media REAL NULL,
            maximo REAL NULL,
            amostras INTEGER NOT NULL,
            origem INTEGER NOT NULL,
            PRIMARY KEY (ano, mes, metrica)
        );

        CREATE TABLE dias_consolidados (
            dia TEXT NOT NULL PRIMARY KEY,
            consolidado_em_utc_ms INTEGER NOT NULL
        );
        """,
        // v2: id do fuso usado na consolidação de cada dia (N7.1 item 3).
        """
        ALTER TABLE dias_consolidados ADD COLUMN fuso_id TEXT NULL;
        """,
        // v3: índice composto para leitura limitada de eventos recentes por categoria (ex.: avisos no painel).
        """
        CREATE INDEX ix_eventos_categoria_instante ON eventos (categoria, instante_utc_ms DESC);
        """
    ];

    private readonly string _diretorioDados;
    private readonly string _stringConexao;
    private readonly string _stringConexaoMigracao;
    private readonly Func<TimeZoneInfo> _fusoLocal;
    private readonly OpcoesHistorico _opcoes;
    private readonly IRelogio _relogio;
    private readonly Action<string>? _registrarAviso;
    private readonly object _trava = new();
    private bool _esquemaPronto;
    private long _descartadasDiaConsolidado;
    private long _descartadasInstanteInvalido;

    public RepositorioHistoricoSqlite(
        string diretorioDados,
        Func<TimeZoneInfo> fusoLocal,
        OpcoesHistorico? opcoes = null,
        IRelogio? relogio = null,
        Action<string>? registrarAviso = null)
    {
        if (string.IsNullOrWhiteSpace(diretorioDados))
        {
            throw new ArgumentException("O diretório de dados não pode ser vazio.", nameof(diretorioDados));
        }

        _fusoLocal = fusoLocal ?? throw new ArgumentNullException(nameof(fusoLocal));
        _opcoes = opcoes ?? OpcoesHistorico.Padrao;
        if (_opcoes.DiasRetencaoDetalhada < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(opcoes), "A retenção detalhada deve ser de pelo menos 1 dia.");
        }

        _relogio = relogio ?? new RelogioSistema();
        _registrarAviso = registrarAviso;
        _diretorioDados = diretorioDados;
        CaminhoBanco = Path.Combine(diretorioDados, NomeArquivoPadrao);
        // Pooling ligado para leitura/escrita normais; a migração inicial usa conexão sem pool para fechar o arquivo antes da ACL restrita.
        _stringConexao = new SqliteConnectionStringBuilder
        {
            DataSource = CaminhoBanco,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = true
        }.ToString();
        _stringConexaoMigracao = new SqliteConnectionStringBuilder
        {
            DataSource = CaminhoBanco,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();
    }

    public void Dispose()
    {
        using var conexao = new SqliteConnection(_stringConexao);
        SqliteConnection.ClearPool(conexao);
    }

    public string CaminhoBanco { get; }

    /// <summary>Amostras e eventos descartados porque o dia local já estava consolidado (D9, imutável).</summary>
    public long DescartadasDiaConsolidado => Interlocked.Read(ref _descartadasDiaConsolidado);

    /// <summary>Amostras descartadas por instante fora da janela (mais de 5 min à frente ou mais de 2 dias atrás).</summary>
    public long DescartadasInstanteInvalido => Interlocked.Read(ref _descartadasInstanteInvalido);

    /// <summary>
    /// Cria diretório, banco, migrações e ACL na primeira operação (preguiçoso): construir o repositório não toca o disco.
    /// </summary>
    private void GarantirEsquema()
    {
        lock (_trava)
        {
            if (_esquemaPronto)
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                FabricaAclArquivosWindows.GarantirDiretorioRestrito(_diretorioDados);
            }
            else
            {
                Directory.CreateDirectory(_diretorioDados);
            }

            Migrar();

            if (OperatingSystem.IsWindows())
            {
                FabricaAclArquivosWindows.AplicarAclArquivoRestrito(CaminhoBanco);
            }

            _esquemaPronto = true;
        }
    }

    public async Task RegistrarAmostrasAsync(IReadOnlyList<AmostraHistorico> amostras, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(amostras);
        if (amostras.Count == 0)
        {
            return;
        }

        var fuso = _fusoLocal();
        var agora = _relogio.AgoraUtc;
        var limiteFuturo = agora + TolerenciaFuturoAmostra;
        var limitePassado = agora - IdadeMaximaAmostra;
        var descartadasInstante = 0;
        var descartadasConsolidado = 0;

        var candidatas = new List<(AmostraHistorico Amostra, string Dia)>(amostras.Count);
        DateOnly? ultimoDiaLocal = null;
        string? ultimoDiaFormatado = null;
        string? primeiroDia = null;
        HashSet<string>? diasDistintos = null;

        foreach (var amostra in amostras)
        {
            if (!Enum.IsDefined(amostra.Metrica))
            {
                throw new ArgumentException($"Métrica de histórico desconhecida: {amostra.Metrica}.", nameof(amostras));
            }

            if (amostra.InstanteUtc > limiteFuturo || amostra.InstanteUtc < limitePassado)
            {
                descartadasInstante++;
                continue;
            }

            var diaLocal = CatalogoHistorico.DiaLocal(amostra.InstanteUtc, fuso);
            string diaFormatado;
            if (ultimoDiaLocal == diaLocal && ultimoDiaFormatado is not null)
            {
                diaFormatado = ultimoDiaFormatado;
            }
            else
            {
                diaFormatado = FormatarDia(diaLocal);
                ultimoDiaLocal = diaLocal;
                ultimoDiaFormatado = diaFormatado;
            }

            candidatas.Add((amostra, diaFormatado));

            if (primeiroDia is null)
            {
                primeiroDia = diaFormatado;
            }
            else if (!string.Equals(primeiroDia, diaFormatado, StringComparison.Ordinal))
            {
                diasDistintos ??= new HashSet<string>(StringComparer.Ordinal) { primeiroDia };
                diasDistintos.Add(diaFormatado);
            }
        }

        if (candidatas.Count == 0)
        {
            RegistrarDescartes(descartadasInstante, 0, "amostras");
            return;
        }

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        // BEGIN IMMEDIATE: a checagem de dia consolidado e a gravação ficam serializadas com a consolidação.
        using var tx = conexao.BeginTransaction(IsolationLevel.Serializable);

        HashSet<string>? consolidados = null;
        if (diasDistintos is null)
        {
            if (await DiaEstaConsolidadoAsync(conexao, tx, primeiroDia!, cancellationToken).ConfigureAwait(false))
            {
                tx.Rollback();
                RegistrarDescartes(descartadasInstante, candidatas.Count, "amostras");
                return;
            }
        }
        else
        {
            consolidados = await LerDiasConsolidadosPorListaAsync(conexao, tx, diasDistintos, cancellationToken).ConfigureAwait(false);
        }

        await using (var insercao = Comando(conexao, tx, "INSERT INTO amostras (instante_utc_ms, metrica, valor, origem) VALUES ($instante, $metrica, $valor, $origem);"))
        {
            var pInstante = insercao.Parameters.Add("$instante", SqliteType.Integer);
            var pMetrica = insercao.Parameters.Add("$metrica", SqliteType.Integer);
            var pValor = insercao.Parameters.Add("$valor", SqliteType.Real);
            var pOrigem = insercao.Parameters.Add("$origem", SqliteType.Integer);

            foreach (var (amostra, dia) in candidatas)
            {
                if (consolidados is not null && consolidados.Contains(dia))
                {
                    descartadasConsolidado++;
                    continue;
                }

                var (valor, origem) = Normalizar(amostra.Valor, amostra.Origem);
                pInstante.Value = amostra.InstanteUtc.ToUnixTimeMilliseconds();
                pMetrica.Value = (int)amostra.Metrica;
                pValor.Value = (object?)valor ?? DBNull.Value;
                pOrigem.Value = (int)origem;
                await insercao.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }

        tx.Commit();
        RegistrarDescartes(descartadasInstante, descartadasConsolidado, "amostras");
    }

    public async Task RegistrarEventoAsync(EventoHistorico evento, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(evento);
        if (string.IsNullOrWhiteSpace(evento.Categoria) || string.IsNullOrWhiteSpace(evento.DescricaoPtBr))
        {
            throw new ArgumentException("Evento precisa de categoria e descrição.", nameof(evento));
        }

        var fuso = _fusoLocal();
        var diaEvento = FormatarDia(CatalogoHistorico.DiaLocal(evento.InstanteUtc, fuso));
        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        using var tx = conexao.BeginTransaction(IsolationLevel.Serializable);

        if (await DiaEstaConsolidadoAsync(conexao, tx, diaEvento, cancellationToken).ConfigureAwait(false))
        {
            tx.Rollback();
            RegistrarDescartes(0, 1, "eventos");
            return;
        }

        await using (var insercao = Comando(conexao, tx,
                         "INSERT INTO eventos (instante_utc_ms, categoria, descricao, chave) VALUES ($instante, $categoria, $descricao, $chave);"))
        {
            insercao.Parameters.AddWithValue("$instante", evento.InstanteUtc.ToUnixTimeMilliseconds());
            insercao.Parameters.AddWithValue("$categoria", evento.Categoria);
            insercao.Parameters.AddWithValue("$descricao", evento.DescricaoPtBr);
            insercao.Parameters.AddWithValue("$chave", (object?)evento.Chave ?? DBNull.Value);
            await insercao.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        tx.Commit();
    }

    private void RegistrarDescartes(int porInstante, int porDiaConsolidado, string tipo)
    {
        if (porInstante > 0)
        {
            Interlocked.Add(ref _descartadasInstanteInvalido, porInstante);
        }

        if (porDiaConsolidado > 0)
        {
            Interlocked.Add(ref _descartadasDiaConsolidado, porDiaConsolidado);
        }

        // Log sem dados sensíveis: só contagens e o tipo do registro.
        if (porInstante > 0)
        {
            _registrarAviso?.Invoke($"Histórico: {porInstante} {tipo} descartada(s) por horário fora da janela aceita.");
        }

        if (porDiaConsolidado > 0)
        {
            _registrarAviso?.Invoke($"Histórico: {porDiaConsolidado} {tipo} tardia(s) descartada(s) por dia já consolidado.");
        }
    }

    public async Task<SerieHistorico> ObterSerieAsync(MetricaHistorico metrica, DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
    {
        if (!Enum.IsDefined(metrica))
        {
            throw new ArgumentException("Métrica de histórico desconhecida.", nameof(metrica));
        }

        ValidarIntervalo(inicioUtc, fimUtc);
        var pontos = new List<PontoSerie>();

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            "SELECT instante_utc_ms, valor, origem FROM amostras WHERE metrica = $metrica AND instante_utc_ms >= $inicio AND instante_utc_ms < $fim ORDER BY instante_utc_ms, rowid;");
        consulta.Parameters.AddWithValue("$metrica", (int)metrica);
        consulta.Parameters.AddWithValue("$inicio", inicioUtc.ToUnixTimeMilliseconds());
        consulta.Parameters.AddWithValue("$fim", fimUtc.ToUnixTimeMilliseconds());

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var instante = DateTimeOffset.FromUnixTimeMilliseconds(leitor.GetInt64(0));
            var valor = leitor.IsDBNull(1) ? (double?)null : leitor.GetDouble(1);
            var origem = valor is null ? OrigemValor.Indisponivel : (OrigemValor)leitor.GetInt32(2);
            pontos.Add(new PontoSerie(instante, valor, origem));
        }

        return new SerieHistorico(metrica, CatalogoHistorico.NomePtBr(metrica), CatalogoHistorico.Unidade(metrica), pontos);
    }

    public async Task<IReadOnlyDictionary<MetricaHistorico, SerieHistorico>> ObterSeriesAsync(
        IReadOnlyCollection<MetricaHistorico> metricas,
        DateTimeOffset inicioUtc,
        DateTimeOffset fimUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(metricas);
        ValidarIntervalo(inicioUtc, fimUtc);

        var distintas = new List<MetricaHistorico>(metricas.Count);
        var vistas = new HashSet<MetricaHistorico>();
        foreach (var metrica in metricas)
        {
            if (!Enum.IsDefined(metrica))
            {
                throw new ArgumentException("Métrica de histórico desconhecida.", nameof(metricas));
            }

            if (vistas.Add(metrica))
            {
                distintas.Add(metrica);
            }
        }

        if (distintas.Count == 0)
        {
            return new Dictionary<MetricaHistorico, SerieHistorico>();
        }

        var pontosPorMetrica = distintas.ToDictionary(m => m, _ => new List<PontoSerie>());
        // Para múltiplas métricas, +metrica orienta o SQLite a usar ix_amostras_instante em ordem natural (instante_utc_ms, rowid) sem temp B-tree.
        var filtroMetrica = distintas.Count == 1
            ? "metrica = $m0"
            : $"+metrica IN ({string.Join(", ", Enumerable.Range(0, distintas.Count).Select(i => $"$m{i}"))})";

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            $"SELECT metrica, instante_utc_ms, valor, origem FROM amostras WHERE {filtroMetrica} AND instante_utc_ms >= $inicio AND instante_utc_ms < $fim ORDER BY instante_utc_ms, rowid;");
        for (var i = 0; i < distintas.Count; i++)
        {
            consulta.Parameters.AddWithValue($"$m{i}", (int)distintas[i]);
        }

        consulta.Parameters.AddWithValue("$inicio", inicioUtc.ToUnixTimeMilliseconds());
        consulta.Parameters.AddWithValue("$fim", fimUtc.ToUnixTimeMilliseconds());

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            var metrica = (MetricaHistorico)leitor.GetInt32(0);
            var instante = DateTimeOffset.FromUnixTimeMilliseconds(leitor.GetInt64(1));
            var valor = leitor.IsDBNull(2) ? (double?)null : leitor.GetDouble(2);
            var origem = valor is null ? OrigemValor.Indisponivel : (OrigemValor)leitor.GetInt32(3);
            pontosPorMetrica[metrica].Add(new PontoSerie(instante, valor, origem));
        }

        return pontosPorMetrica.ToDictionary(
            kvp => kvp.Key,
            kvp => new SerieHistorico(
                kvp.Key,
                CatalogoHistorico.NomePtBr(kvp.Key),
                CatalogoHistorico.Unidade(kvp.Key),
                kvp.Value));
    }

    public async Task<IReadOnlyList<EventoHistorico>> ObterEventosAsync(DateTimeOffset inicioUtc, DateTimeOffset fimUtc, CancellationToken cancellationToken = default)
    {
        ValidarIntervalo(inicioUtc, fimUtc);
        var eventos = new List<EventoHistorico>();

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            "SELECT instante_utc_ms, categoria, descricao, chave FROM eventos WHERE instante_utc_ms >= $inicio AND instante_utc_ms < $fim ORDER BY instante_utc_ms, rowid;");
        consulta.Parameters.AddWithValue("$inicio", inicioUtc.ToUnixTimeMilliseconds());
        consulta.Parameters.AddWithValue("$fim", fimUtc.ToUnixTimeMilliseconds());

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            eventos.Add(new EventoHistorico(
                DateTimeOffset.FromUnixTimeMilliseconds(leitor.GetInt64(0)),
                leitor.GetString(1),
                leitor.GetString(2),
                leitor.IsDBNull(3) ? null : leitor.GetString(3)));
        }

        return eventos;
    }

    public async Task<IReadOnlyList<EventoHistorico>> ObterEventosRecentesPorCategoriaAsync(
        string categoria,
        DateTimeOffset inicioUtc,
        DateTimeOffset fimUtc,
        int limite,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(categoria))
        {
            throw new ArgumentException("A categoria não pode ser vazia.", nameof(categoria));
        }

        ValidarIntervalo(inicioUtc, fimUtc);
        if (limite < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(limite), "O limite não pode ser negativo.");
        }

        if (limite == 0)
        {
            return Array.Empty<EventoHistorico>();
        }

        var eventos = new List<EventoHistorico>(Math.Min(limite, 64));

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            "SELECT instante_utc_ms, categoria, descricao, chave FROM eventos WHERE categoria = $categoria AND instante_utc_ms >= $inicio AND instante_utc_ms < $fim ORDER BY instante_utc_ms DESC, rowid LIMIT $limite;");
        consulta.Parameters.AddWithValue("$categoria", categoria);
        consulta.Parameters.AddWithValue("$inicio", inicioUtc.ToUnixTimeMilliseconds());
        consulta.Parameters.AddWithValue("$fim", fimUtc.ToUnixTimeMilliseconds());
        consulta.Parameters.AddWithValue("$limite", limite);

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            eventos.Add(new EventoHistorico(
                DateTimeOffset.FromUnixTimeMilliseconds(leitor.GetInt64(0)),
                leitor.GetString(1),
                leitor.GetString(2),
                leitor.IsDBNull(3) ? null : leitor.GetString(3)));
        }

        return eventos;
    }

    public async Task<IReadOnlyList<ResumoDiario>> ObterResumosDiariosAsync(DateOnly inicio, DateOnly fim, CancellationToken cancellationToken = default)
    {
        if (fim < inicio)
        {
            throw new ArgumentException("O fim não pode ser anterior ao início.", nameof(fim));
        }

        var resumos = new List<ResumoDiario>();
        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            "SELECT dia, metrica, minimo, media, maximo, amostras, origem FROM resumos_diarios WHERE dia >= $inicio AND dia <= $fim ORDER BY dia, metrica;");
        consulta.Parameters.AddWithValue("$inicio", FormatarDia(inicio));
        consulta.Parameters.AddWithValue("$fim", FormatarDia(fim));

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            resumos.Add(new ResumoDiario(
                DateOnly.ParseExact(leitor.GetString(0), FormatoDia, CultureInfo.InvariantCulture),
                (MetricaHistorico)leitor.GetInt32(1),
                LerReal(leitor, 2),
                LerReal(leitor, 3),
                LerReal(leitor, 4),
                leitor.GetInt32(5),
                (OrigemValor)leitor.GetInt32(6)));
        }

        return resumos;
    }

    public async Task<IReadOnlyList<ResumoMensal>> ObterResumosMensaisAsync(int anoInicio, int mesInicio, int anoFim, int mesFim, CancellationToken cancellationToken = default)
    {
        var chaveInicio = (anoInicio * 100) + mesInicio;
        var chaveFim = (anoFim * 100) + mesFim;
        if (chaveFim < chaveInicio)
        {
            throw new ArgumentException("O mês final não pode ser anterior ao inicial.", nameof(anoFim));
        }

        var resumos = new List<ResumoMensal>();
        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        await using var consulta = Comando(conexao, null,
            "SELECT ano, mes, metrica, minimo, media, maximo, amostras, origem FROM resumos_mensais WHERE (ano * 100 + mes) BETWEEN $inicio AND $fim ORDER BY ano, mes, metrica;");
        consulta.Parameters.AddWithValue("$inicio", chaveInicio);
        consulta.Parameters.AddWithValue("$fim", chaveFim);

        await using var leitor = await consulta.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await leitor.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            resumos.Add(new ResumoMensal(
                leitor.GetInt32(0),
                leitor.GetInt32(1),
                (MetricaHistorico)leitor.GetInt32(2),
                LerReal(leitor, 3),
                LerReal(leitor, 4),
                LerReal(leitor, 5),
                leitor.GetInt32(6),
                (OrigemValor)leitor.GetInt32(7)));
        }

        return resumos;
    }

    public async Task<ResultadoManutencaoHistorico> ConsolidarEExpurgarAsync(DateTimeOffset agoraUtc, CancellationToken cancellationToken = default)
    {
        var fuso = _fusoLocal();
        var hoje = CatalogoHistorico.DiaLocal(agoraUtc, fuso);

        await using var conexao = await AbrirAsync(cancellationToken).ConfigureAwait(false);
        // BEGIN IMMEDIATE: a escrita de consolidação e expurgo pega o lock de escrita já no início (evita BUSY_SNAPSHOT em WAL).
        using var tx = conexao.BeginTransaction(IsolationLevel.Serializable);

        var diasConsolidados = await ConsolidarDiasEncerradosAsync(conexao, tx, agoraUtc, hoje, fuso, cancellationToken).ConfigureAwait(false);
        var (amostrasRemovidas, eventosRemovidos) = await ExpurgarAsync(conexao, tx, agoraUtc, hoje, fuso, cancellationToken).ConfigureAwait(false);

        tx.Commit();
        return new ResultadoManutencaoHistorico(diasConsolidados, amostrasRemovidas, eventosRemovidos);
    }

    // ------------------------------------------------------------------ consolidação

    private async Task<int> ConsolidarDiasEncerradosAsync(
        SqliteConnection conexao, SqliteTransaction tx, DateTimeOffset agoraUtc, DateOnly hoje, TimeZoneInfo fuso, CancellationToken ct)
    {
        var menorAmostra = await ScalarInteiroAsync(conexao, tx, "SELECT MIN(instante_utc_ms) FROM amostras;", ct).ConfigureAwait(false);
        var menorEvento = await ScalarInteiroAsync(conexao, tx, "SELECT MIN(instante_utc_ms) FROM eventos;", ct).ConfigureAwait(false);
        var menores = new[] { menorAmostra, menorEvento }.Where(v => v is not null).Select(v => v!.Value).ToArray();
        if (menores.Length == 0)
        {
            return 0;
        }

        var diaInicial = CatalogoHistorico.DiaLocal(DateTimeOffset.FromUnixTimeMilliseconds(menores.Min()), fuso);
        if (diaInicial >= hoje)
        {
            return 0;
        }

        var jaConsolidados = await LerDiasConsolidadosNoIntervaloAsync(conexao, tx, diaInicial, hoje, ct).ConfigureAwait(false);

        var novos = 0;
        var meses = new SortedSet<(int Ano, int Mes)>();
        for (var dia = diaInicial; dia < hoje; dia = dia.AddDays(1))
        {
            if (jaConsolidados.Contains(FormatarDia(dia)))
            {
                continue;
            }

            await ConsolidarDiaAsync(conexao, tx, dia, agoraUtc, fuso, ct).ConfigureAwait(false);
            novos++;
            meses.Add((dia.Year, dia.Month));
        }

        foreach (var (ano, mes) in meses)
        {
            await RecalcularMensalAsync(conexao, tx, ano, mes, ct).ConfigureAwait(false);
        }

        return novos;
    }

    private static async Task ConsolidarDiaAsync(
        SqliteConnection conexao, SqliteTransaction tx, DateOnly dia, DateTimeOffset agoraUtc, TimeZoneInfo fuso, CancellationToken ct)
    {
        var inicio = CatalogoHistorico.InicioDoDiaUtc(dia, fuso).ToUnixTimeMilliseconds();
        var fim = CatalogoHistorico.InicioDoDiaUtc(dia.AddDays(1), fuso).ToUnixTimeMilliseconds();

        var porMetrica = new SortedDictionary<int, List<(double? Valor, OrigemValor Origem)>>();
        await using (var leitura = Comando(conexao, tx,
                         "SELECT metrica, valor, origem FROM amostras WHERE instante_utc_ms >= $inicio AND instante_utc_ms < $fim;"))
        {
            leitura.Parameters.AddWithValue("$inicio", inicio);
            leitura.Parameters.AddWithValue("$fim", fim);
            await using var leitor = await leitura.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await leitor.ReadAsync(ct).ConfigureAwait(false))
            {
                var metrica = leitor.GetInt32(0);
                var valor = LerReal(leitor, 1);
                var origem = (OrigemValor)leitor.GetInt32(2);
                if (!porMetrica.TryGetValue(metrica, out var lista))
                {
                    lista = [];
                    porMetrica[metrica] = lista;
                }

                lista.Add((valor, origem));
            }
        }

        await using (var limpar = Comando(conexao, tx, "DELETE FROM resumos_diarios WHERE dia = $dia;"))
        {
            limpar.Parameters.AddWithValue("$dia", FormatarDia(dia));
            await limpar.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using (var gravar = Comando(conexao, tx,
                         "INSERT INTO resumos_diarios (dia, metrica, minimo, media, maximo, amostras, origem) VALUES ($dia, $metrica, $minimo, $media, $maximo, $amostras, $origem);"))
        {
            foreach (var (metrica, lista) in porMetrica)
            {
                var validos = lista.Where(x => x.Valor is not null).Select(x => (Valor: x.Valor!.Value, x.Origem)).ToArray();
                double? minimo = null, media = null, maximo = null;
                var origem = OrigemValor.Indisponivel;
                if (validos.Length > 0)
                {
                    minimo = validos.Min(x => x.Valor);
                    maximo = validos.Max(x => x.Valor);
                    media = validos.Average(x => x.Valor);
                    origem = validos.Select(x => x.Origem).Aggregate(CatalogoHistorico.Pior);
                }

                gravar.Parameters.Clear();
                gravar.Parameters.AddWithValue("$dia", FormatarDia(dia));
                gravar.Parameters.AddWithValue("$metrica", metrica);
                gravar.Parameters.AddWithValue("$minimo", (object?)minimo ?? DBNull.Value);
                gravar.Parameters.AddWithValue("$media", (object?)media ?? DBNull.Value);
                gravar.Parameters.AddWithValue("$maximo", (object?)maximo ?? DBNull.Value);
                gravar.Parameters.AddWithValue("$amostras", validos.Length);
                gravar.Parameters.AddWithValue("$origem", (int)origem);
                await gravar.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        await using var marcar = Comando(conexao, tx,
            "INSERT OR REPLACE INTO dias_consolidados (dia, consolidado_em_utc_ms, fuso_id) VALUES ($dia, $consolidadoEm, $fuso);");
        marcar.Parameters.AddWithValue("$dia", FormatarDia(dia));
        marcar.Parameters.AddWithValue("$consolidadoEm", agoraUtc.ToUnixTimeMilliseconds());
        marcar.Parameters.AddWithValue("$fuso", fuso.Id);
        await marcar.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task RecalcularMensalAsync(SqliteConnection conexao, SqliteTransaction tx, int ano, int mes, CancellationToken ct)
    {
        var primeiroDia = new DateOnly(ano, mes, 1);
        var ultimoDia = new DateOnly(ano, mes, DateTime.DaysInMonth(ano, mes));

        var porMetrica = new SortedDictionary<int, List<(double? Minimo, double? Media, double? Maximo, int Amostras, OrigemValor Origem)>>();
        await using (var leitura = Comando(conexao, tx,
                         "SELECT metrica, minimo, media, maximo, amostras, origem FROM resumos_diarios WHERE dia >= $inicio AND dia <= $fim;"))
        {
            leitura.Parameters.AddWithValue("$inicio", FormatarDia(primeiroDia));
            leitura.Parameters.AddWithValue("$fim", FormatarDia(ultimoDia));
            await using var leitor = await leitura.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await leitor.ReadAsync(ct).ConfigureAwait(false))
            {
                var metrica = leitor.GetInt32(0);
                if (!porMetrica.TryGetValue(metrica, out var lista))
                {
                    lista = [];
                    porMetrica[metrica] = lista;
                }

                lista.Add((LerReal(leitor, 1), LerReal(leitor, 2), LerReal(leitor, 3), leitor.GetInt32(4), (OrigemValor)leitor.GetInt32(5)));
            }
        }

        await using (var limpar = Comando(conexao, tx, "DELETE FROM resumos_mensais WHERE ano = $ano AND mes = $mes;"))
        {
            limpar.Parameters.AddWithValue("$ano", ano);
            limpar.Parameters.AddWithValue("$mes", mes);
            await limpar.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        await using var gravar = Comando(conexao, tx,
            "INSERT INTO resumos_mensais (ano, mes, metrica, minimo, media, maximo, amostras, origem) VALUES ($ano, $mes, $metrica, $minimo, $media, $maximo, $amostras, $origem);");
        foreach (var (metrica, lista) in porMetrica)
        {
            // Média ponderada pelo número de amostras válidas de cada dia; dias sem valor não entram nos cálculos.
            var comValor = lista.Where(x => x.Amostras > 0 && x.Media is not null).ToArray();
            var total = comValor.Sum(x => x.Amostras);
            double? minimo = null, media = null, maximo = null;
            var origem = OrigemValor.Indisponivel;
            if (comValor.Length > 0)
            {
                minimo = comValor.Min(x => x.Minimo);
                maximo = comValor.Max(x => x.Maximo);
                media = comValor.Sum(x => x.Media!.Value * x.Amostras) / total;
                origem = comValor.Select(x => x.Origem).Aggregate(CatalogoHistorico.Pior);
            }

            gravar.Parameters.Clear();
            gravar.Parameters.AddWithValue("$ano", ano);
            gravar.Parameters.AddWithValue("$mes", mes);
            gravar.Parameters.AddWithValue("$metrica", metrica);
            gravar.Parameters.AddWithValue("$minimo", (object?)minimo ?? DBNull.Value);
            gravar.Parameters.AddWithValue("$media", (object?)media ?? DBNull.Value);
            gravar.Parameters.AddWithValue("$maximo", (object?)maximo ?? DBNull.Value);
            gravar.Parameters.AddWithValue("$amostras", total);
            gravar.Parameters.AddWithValue("$origem", (int)origem);
            await gravar.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<(int Amostras, int Eventos)> ExpurgarAsync(
        SqliteConnection conexao, SqliteTransaction tx, DateTimeOffset agoraUtc, DateOnly hoje, TimeZoneInfo fuso, CancellationToken ct)
    {
        // O corte nunca passa do início de hoje: tudo antes disso já foi consolidado nesta mesma transação.
        var limiteRetencao = agoraUtc.AddDays(-_opcoes.DiasRetencaoDetalhada).ToUnixTimeMilliseconds();
        var inicioHoje = CatalogoHistorico.InicioDoDiaUtc(hoje, fuso).ToUnixTimeMilliseconds();
        var corte = Math.Min(limiteRetencao, inicioHoje);

        int amostras;
        await using (var expurgoAmostras = Comando(conexao, tx, "DELETE FROM amostras WHERE instante_utc_ms < $corte;"))
        {
            expurgoAmostras.Parameters.AddWithValue("$corte", corte);
            amostras = await expurgoAmostras.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        int eventos;
        await using (var expurgoEventos = Comando(conexao, tx, "DELETE FROM eventos WHERE instante_utc_ms < $corte;"))
        {
            expurgoEventos.Parameters.AddWithValue("$corte", corte);
            eventos = await expurgoEventos.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return (amostras, eventos);
    }

    // ------------------------------------------------------------------ auxiliares

    private void Migrar()
    {
        using var conexao = new SqliteConnection(_stringConexaoMigracao);
        conexao.Open();

        using (var wal = conexao.CreateCommand())
        {
            wal.CommandText = "PRAGMA journal_mode = WAL;";
            wal.ExecuteScalar();
        }

        var versao = LerVersao(conexao);
        if (versao > VersaoEsquemaAtual)
        {
            throw new InvalidOperationException("O historico.db foi criado por uma versão mais nova do NotebookBot.");
        }

        for (var alvo = versao + 1; alvo <= Migracoes.Length; alvo++)
        {
            using var tx = conexao.BeginTransaction();
            using (var cmd = Comando(conexao, tx, Migracoes[alvo - 1]))
            {
                cmd.ExecuteNonQuery();
            }

            using (var pragma = Comando(conexao, tx, $"PRAGMA user_version = {alvo};"))
            {
                pragma.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    private static int LerVersao(SqliteConnection conexao)
    {
        using var cmd = conexao.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        return Convert.ToInt32(cmd.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private async Task<SqliteConnection> AbrirAsync(CancellationToken ct)
    {
        GarantirEsquema();
        var conexao = new SqliteConnection(_stringConexao);
        try
        {
            await conexao.OpenAsync(ct).ConfigureAwait(false);
            return conexao;
        }
        catch
        {
            await conexao.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static SqliteCommand Comando(SqliteConnection conexao, SqliteTransaction? tx, string sql)
    {
        var cmd = conexao.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        return cmd;
    }

    private static async Task<long?> ScalarInteiroAsync(SqliteConnection conexao, SqliteTransaction tx, string sql, CancellationToken ct)
    {
        await using var cmd = Comando(conexao, tx, sql);
        var resultado = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return resultado is null or DBNull ? null : Convert.ToInt64(resultado, CultureInfo.InvariantCulture);
    }

    private static async Task<bool> DiaEstaConsolidadoAsync(
        SqliteConnection conexao, SqliteTransaction tx, string dia, CancellationToken ct)
    {
        await using var cmd = Comando(conexao, tx, SqlVerificarDiaConsolidado);
        cmd.Parameters.AddWithValue("$dia", dia);
        var resultado = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return resultado is not null and not DBNull;
    }

    private static async Task<HashSet<string>> LerDiasConsolidadosPorListaAsync(
        SqliteConnection conexao, SqliteTransaction tx, IReadOnlyCollection<string> dias, CancellationToken ct)
    {
        var encontrados = new HashSet<string>(StringComparer.Ordinal);
        if (dias.Count == 0)
        {
            return encontrados;
        }

        await using var cmd = Comando(conexao, tx, MontarSqlLerDiasConsolidadosLista(dias.Count));
        var indice = 0;
        foreach (var dia in dias)
        {
            cmd.Parameters.AddWithValue($"$d{indice++}", dia);
        }

        await using var leitor = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await leitor.ReadAsync(ct).ConfigureAwait(false))
        {
            encontrados.Add(leitor.GetString(0));
        }

        return encontrados;
    }

    private static async Task<HashSet<string>> LerDiasConsolidadosNoIntervaloAsync(
        SqliteConnection conexao, SqliteTransaction tx, DateOnly inicioInclusivo, DateOnly fimExclusivo, CancellationToken ct)
    {
        var dias = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = Comando(conexao, tx, SqlLerDiasConsolidadosIntervalo);
        cmd.Parameters.AddWithValue("$inicio", FormatarDia(inicioInclusivo));
        cmd.Parameters.AddWithValue("$fim", FormatarDia(fimExclusivo));
        await using var leitor = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await leitor.ReadAsync(ct).ConfigureAwait(false))
        {
            dias.Add(leitor.GetString(0));
        }

        return dias;
    }

    private static (double? Valor, OrigemValor Origem) Normalizar(double? valor, OrigemValor origem)
    {
        if (!Enum.IsDefined(origem))
        {
            throw new ArgumentOutOfRangeException(nameof(origem), "Origem de valor desconhecida.");
        }

        if (valor is null || !double.IsFinite(valor.Value) || origem == OrigemValor.Indisponivel)
        {
            return (null, OrigemValor.Indisponivel);
        }

        return (valor, origem);
    }

    private static double? LerReal(SqliteDataReader leitor, int indice)
        => leitor.IsDBNull(indice) ? null : leitor.GetDouble(indice);

    private static string FormatarDia(DateOnly dia) => dia.ToString(FormatoDia, CultureInfo.InvariantCulture);

    private static void ValidarIntervalo(DateTimeOffset inicioUtc, DateTimeOffset fimUtc)
    {
        if (fimUtc < inicioUtc)
        {
            throw new ArgumentException("O fim não pode ser anterior ao início.", nameof(fimUtc));
        }
    }
}
