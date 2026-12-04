using Microsoft.EntityFrameworkCore;
using SIG_Defesa_Civil.API.Data.DTO.Requests;
using SIG_Defesa_Civil.API.Data.DTO.Requests.Arquivos;
using SIG_Defesa_Civil.API.Data.DTO.Requests.Ocorrencias;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Arquivos;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Ocorrencias;
using SIG_Defesa_Civil.API.Data.DTO.Responses;
using SIG_Defesa_Civil.API.Data.DTO.Responses.Usuairos;
using SIG_Defesa_Civil.API.Data.Models;
using SIG_Defesa_Civil.API.Data.Models.Tabelas;
using SIG_Defesa_Civil.API.Enums;
using SIG_Defesa_Civil.API.Exceptions;
using SIG_Defesa_Civil.API.Helper;
using SIG_Defesa_Civil.API.Services.Storage;

namespace SIG_Defesa_Civil.API.Services.Ocorrencia
{
    public class OcorrenciaService : IOcorrenciaService
    {
        private readonly DefesaCivilContext _context;
        private readonly IStorageService _storageService;
        private readonly ILogger<OcorrenciaService> _logger;

        public OcorrenciaService(
            DefesaCivilContext context,
            IStorageService storageService,
            ILogger<OcorrenciaService> logger)
        {
            _context = context;
            _storageService = storageService;
            _logger = logger;
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // ETAPA 1 — CRIAÇÃO
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task<OcorrenciaCriadaDto> CriarOcorrenciaAsync(CriarOcorrenciaRequest request)
        {
            await using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                _logger.LogInformation("Iniciando criação de ocorrência para cidadão {Cpf}", request.Cidadao.Cpf);

                // 1. Montar os dados do solicitante. Cidadãos não possuem conta —
                //    os dados ficam na própria ocorrência, congelados no momento da
                //    abertura. Como a abertura é pública, não há usuário autenticado:
                //    CriadoPorId e EnviadoPorUserId ficam nulos.
                var solicitante = new Data.Entities.Tabelas.Ocorrencia.SolicitanteOcorrencia
                {
                    Nome = request.Cidadao.Nome,
                    Cpf = SomenteDigitos(request.Cidadao.Cpf),
                    Rg = request.Cidadao.Rg,
                    OrgaoEmissor = request.Cidadao.OrgaoEmissor,
                    Email = request.Cidadao.Email,
                    Telefone = request.Cidadao.Telefone,
                    Celular = request.Cidadao.Celular
                };

                // 2. Gerar protocolo via sequence PostgreSQL
                var numeroSequence = await ObterProximoNumeroSequenceAsync();
                var protocolo = $"{DateTime.Now.Year}-{numeroSequence:D4}";
                _logger.LogInformation("Protocolo gerado: {Protocolo}", protocolo);

                // 3. Criar registro principal
                var ocorrencia = new Data.Entities.Tabelas.Ocorrencia.Ocorrencia
                {
                    Protocolo = protocolo,
                    Solicitante = solicitante,
                    // A coluna é NOT NULL; descrição ausente vira texto vazio.
                    DescricaoProblema = request.DescricaoProblema ?? string.Empty,
                    Status = StatusOcorrencia.ABERTA,
                    CriadoPorId = null,   // abertura pública — sem usuário autenticado
                    AbertaEm = DateTime.UtcNow,
                    AtualizadoEm = DateTime.UtcNow
                };

                _context.Ocorrencias.Add(ocorrencia);
                await _context.SaveChangesAsync();

                // 4. Criar localização vinculada
                var localizacao = new Localizacao
                {
                    OcorrenciaId = ocorrencia.Id,
                    Endereco = request.Local.Endereco,
                    Bairro = request.Local.Bairro,
                    Numero = request.Local.Numero,
                    Cep = request.Local.Cep,
                    Complemento = request.Local.Complemento,
                    Cidade = request.Local.Cidade,
                    Uf = request.Local.Uf,
                    Coordenada = request.Local.Coordenada,
                    Referencia = request.Local.Referencia,
                    NumeroIptu = request.Local.NumeroIptu
                };

                _context.Localizacoes.Add(localizacao);
                await _context.SaveChangesAsync();

                _logger.LogInformation("Ocorrência {Protocolo} salva com ID {Id}", protocolo, ocorrencia.Id);

                // 5. Salvar arquivos no storage
                var arquivosParaUpload = new List<(Stream FileStream, string FileName, TipoArquivo TipoArquivo)>();

                foreach (var arquivo in request.Arquivos)
                {
                    var extensao = Path.GetExtension(arquivo.File.FileName);
                    var nomeUnico = $"{arquivo.TipoArquivo}_{Guid.NewGuid()}{extensao}";
                    var memoryStream = new MemoryStream();
                    await arquivo.File.CopyToAsync(memoryStream);
                    memoryStream.Position = 0;
                    arquivosParaUpload.Add((memoryStream, nomeUnico, arquivo.TipoArquivo));
                }

                List<string> caminhos;
                try
                {
                    caminhos = await _storageService.SalvarArquivosAsync(protocolo, arquivosParaUpload);
                }
                finally
                {
                    foreach (var (stream, _, _) in arquivosParaUpload)
                        await stream.DisposeAsync();
                }

                // 6. Persistir referências dos arquivos
                foreach (var (caminhoRelativo, arquivoOriginal) in caminhos.Zip(request.Arquivos))
                {
                    _context.Arquivos.Add(new Arquivo
                    {
                        OcorrenciaId = ocorrencia.Id,
                        NomeOriginal = arquivoOriginal.File.FileName,
                        TipoArquivo = arquivoOriginal.TipoArquivo.ToString(),
                        CaminhoRelativo = caminhoRelativo,
                        TamanhoBytes = arquivoOriginal.File.Length,
                        EnviadoPorUserId = null,   // enviado pelo cidadão na abertura pública
                        EnviadoEm = DateTime.UtcNow
                    });
                }

                await _context.SaveChangesAsync();
                await transaction.CommitAsync();

                _logger.LogInformation(
                    "Ocorrência {Protocolo} criada com {Count} arquivo(s)", protocolo, caminhos.Count);

                // 7. Log LGPD fora da transação (não pode bloquear o fluxo).
                //    Sem usuário: a abertura partiu do próprio cidadão pelo portal.
                await RegistrarLogLgpdAsync(null, ocorrencia.Id, AcaoLgpd.CRIOU);

                return new OcorrenciaCriadaDto
                {
                    Id = ocorrencia.Id,
                    Protocolo = ocorrencia.Protocolo,
                    AbertaEm = ocorrencia.AbertaEm,
                    Status = ocorrencia.Status,
                    ArquivosSalvos = caminhos.Count
                };
            }
            catch (StorageException ex)
            {
                _logger.LogError(ex, "Falha ao salvar arquivos. Executando rollback.");
                await transaction.RollbackAsync();
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro inesperado ao criar ocorrência. Executando rollback.");
                await transaction.RollbackAsync();
                throw new InvalidOperationException("Erro ao processar a ocorrência. Tente novamente.", ex);
            }
        }

        public async Task<OcorrenciaDetalheDto> ObterDetalhesAsync(int ocorrenciaId)
        {
            var ocorrencia = await _context.Ocorrencias
                .Include(o => o.CriadoPor)
                .Include(o => o.Localizacao)
                .Include(o => o.AvaliacaoRisco).ThenInclude(a => a!.AbertaPorUsuario)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador1)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador2)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador3)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador4)
                .Include(o => o.Agendamentos).ThenInclude(a => a.AgendadoPor)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Tentativas)
                .Include(o => o.Vistorias).ThenInclude(v => v.RegistradoPor)
                .Include(o => o.Vistorias).ThenInclude(v => v.Vistoriador1)
                .Include(o => o.Vistorias).ThenInclude(v => v.Vistoriador2)
                .Include(o => o.Vistorias).ThenInclude(v => v.Vistoriador3)
                .Include(o => o.Vistorias).ThenInclude(v => v.Vistoriador4)
                .Include(o => o.Notificados).ThenInclude(n => n.RegistradoPor)
                .Include(o => o.EncaminhamentoFinal).ThenInclude(e => e!.RelatorioVistoria)
                .Include(o => o.EncaminhamentoFinal).ThenInclude(e => e!.RegistradoPor)
                .Include(o => o.Arquivos)
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            return MapearDetalhe(ocorrencia);
        }

        public async Task<OcorrenciaCriadaDto> AtualizarOcorrenciaAsync(
            int ocorrenciaId,
            AtualizarOcorrenciaRequest request,
            int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .Include(o => o.Localizacao)
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            if (request.DescricaoProblema != null)
                ocorrencia.DescricaoProblema = request.DescricaoProblema;

            if (request.Cidadao != null)
            {
                // Altera apenas esta ocorrência — os dados são um retrato da abertura
                var solicitante = ocorrencia.Solicitante;
                solicitante.Nome = request.Cidadao.Nome ?? solicitante.Nome;
                solicitante.Email = request.Cidadao.Email ?? solicitante.Email;
                solicitante.Telefone = request.Cidadao.Telefone ?? solicitante.Telefone;
                solicitante.Celular = request.Cidadao.Celular ?? solicitante.Celular;
                solicitante.Rg = request.Cidadao.Rg ?? solicitante.Rg;
                solicitante.OrgaoEmissor = request.Cidadao.OrgaoEmissor ?? solicitante.OrgaoEmissor;
            }

            if (request.Local != null && ocorrencia.Localizacao != null)
            {
                var loc = ocorrencia.Localizacao;
                loc.Endereco = request.Local.Endereco ?? loc.Endereco;
                loc.Bairro = request.Local.Bairro ?? loc.Bairro;
                loc.Numero = request.Local.Numero ?? loc.Numero;
                loc.Cep = request.Local.Cep ?? loc.Cep;
                loc.Complemento = request.Local.Complemento ?? loc.Complemento;
                loc.Cidade = request.Local.Cidade ?? loc.Cidade;
                loc.Uf = request.Local.Uf ?? loc.Uf;
                loc.Coordenada = request.Local.Coordenada ?? loc.Coordenada;
                loc.Referencia = request.Local.Referencia ?? loc.Referencia;
                loc.NumeroIptu = request.Local.NumeroIptu ?? loc.NumeroIptu;
            }

            ocorrencia.AtualizadoEm = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            return new OcorrenciaCriadaDto
            {
                Id = ocorrencia.Id,
                Protocolo = ocorrencia.Protocolo,
                AbertaEm = ocorrencia.AbertaEm,
                Status = ocorrencia.Status,
                ArquivosSalvos = 0
            };
        }

        public async Task ExcluirAsync(int ocorrenciaId, int usuarioId, string? motivo = null)
        {
            var ocorrencia = await _context.Ocorrencias
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada ou já excluída.");

            ocorrencia.DeletedAt = DateTime.UtcNow;
            ocorrencia.ExcluidoPorId = usuarioId;
            ocorrencia.Status = StatusOcorrencia.CANCELADA;
            ocorrencia.AtualizadoEm = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogWarning(
                "Ocorrência {Protocolo} excluída (soft-delete) pelo usuário {UsuarioId}. Motivo: {Motivo}",
                ocorrencia.Protocolo, usuarioId, motivo ?? "Não informado");

            await RegistrarLogLgpdAsync(usuarioId, ocorrenciaId, AcaoLgpd.EXCLUIU);
        }

        public async Task RestaurarAsync(int ocorrenciaId, int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .IgnoreQueryFilters()
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt != null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada ou não está excluída.");

            ocorrencia.DeletedAt = null;
            ocorrencia.ExcluidoPorId = null;
            ocorrencia.Status = StatusOcorrencia.CANCELADA; // status neutro — revisar manualmente
            ocorrencia.AtualizadoEm = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Ocorrência {Protocolo} restaurada pelo usuário {UsuarioId}", ocorrencia.Protocolo, usuarioId);
        }

        /// <param name="cpf">CPF, celular ou telefone fixo do solicitante.</param>
        public async Task<OcorrenciaDetalheDto> AcompanharAsync(string protocolo, string cpf)
        {
            var ocorrencia = await _context.Ocorrencias
                .Include(o => o.CriadoPor)
                .Include(o => o.Localizacao)
                .Include(o => o.AvaliacaoRisco).ThenInclude(a => a!.AbertaPorUsuario)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador1)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador2)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador3)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador4)
                .Include(o => o.Agendamentos).ThenInclude(a => a.AgendadoPor)
                .Include(o => o.Agendamentos).ThenInclude(a => a.Tentativas)
                .Include(o => o.Vistorias).ThenInclude(v => v.RegistradoPor)
                .Include(o => o.Notificados).ThenInclude(n => n.RegistradoPor)
                .Include(o => o.EncaminhamentoFinal).ThenInclude(e => e!.RelatorioVistoria)
                .Include(o => o.EncaminhamentoFinal).ThenInclude(e => e!.RegistradoPor)
                .Include(o => o.Arquivos)
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Protocolo == protocolo)
                ?? throw new InvalidOperationException($"Protocolo '{protocolo}' não encontrado.");

            if (!TemComoConferir(ocorrencia.Solicitante))
                throw new InvalidOperationException(SEM_COMO_CONFERIR);

            if (!ConfereSolicitante(ocorrencia.Solicitante, cpf))
                throw new UnauthorizedAccessException(
                    "O CPF ou celular informado não corresponde ao solicitante desta ocorrência.");

            return MapearDetalhe(ocorrencia);
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // LISTAGEM E LGPD
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task<List<OcorrenciaListagemDto>> ListarOcorrenciasMascaradasAsync(
            FiltroOcorrenciaDto? filtros = null,
            PaginacaoDto? paginacao = null)
        {
            _logger.LogInformation("Listagem de ocorrências com mascaramento LGPD");

            try
            {
                var query = _context.Ocorrencias
                    .Include(o => o.Localizacao)
                    .Include(o => o.AvaliacaoRisco)
                    .Include(o => o.Agendamentos).ThenInclude(a => a.Vistoriador1)
                    .Include(o => o.Vistorias)
                    .Include(o => o.Arquivos)
                    .Where(o => o.DeletedAt == null)
                    .AsQueryable();

                if (filtros != null)
                    query = AplicarFiltros(query, filtros);

                query = query.OrderByDescending(o => o.AbertaEm);

                query = paginacao != null
                    ? query.Skip(paginacao.Skip).Take(paginacao.Take)
                    : query.Take(50);

                var ocorrencias = await query.ToListAsync();

                return ocorrencias.Select(o => new OcorrenciaListagemDto
                {
                    Id = o.Id,
                    Protocolo = o.Protocolo,
                    Status = o.Status,

                    Solicitante = new CidadaoMascaradoDto
                    {
                        Nome = MascaramentoHelper.MascararNome(o.Solicitante.Nome),
                        Cpf = MascaramentoHelper.MascararCpf(o.Solicitante.Cpf ?? string.Empty),
                        Email = MascaramentoHelper.MascararEmail(o.Solicitante.Email ?? string.Empty),
                        Telefone = MascaramentoHelper.MascararTelefone(o.Solicitante.Telefone ?? string.Empty)
                    },

                    Bairro = o.Localizacao?.Bairro ?? string.Empty,
                    Cidade = o.Localizacao?.Cidade ?? string.Empty,

                    GrauRiscoInicial = o.AvaliacaoRisco?.GrauRiscoInicial,
                    TipificacaoInicial = o.AvaliacaoRisco?.TipificacaoInicial ?? new(),
                    Emergencia = o.AvaliacaoRisco?.Emergencia,

                    GrauRiscoEfetivo = o.Vistorias.Any()
                        ? o.Vistorias.OrderByDescending(v => v.Numero).First().GrauRiscoEncontrado
                        : (o.AvaliacaoRisco != null ? o.AvaliacaoRisco.GrauRiscoInicial.ToString() : null),

                    NomeVistoriador1 = o.Agendamentos
                        .OrderByDescending(a => a.Numero)
                        .FirstOrDefault()?.Vistoriador1?.Nome,

                    AbertaEm = o.AbertaEm,
                    AtualizadoEm = o.AtualizadoEm,
                    QuantidadeArquivos = o.Arquivos.Count
                }).ToList();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao listar ocorrências mascaradas");
                throw new InvalidOperationException("Erro ao listar ocorrências", ex);
            }
        }

        public async Task<ResumoOcorrenciasDto> ObterResumoAsync(FiltroOcorrenciaDto? filtros = null)
        {
            var query = _context.Ocorrencias
                .Where(o => o.DeletedAt == null)
                .AsQueryable();

            if (filtros != null)
                query = AplicarFiltros(query, filtros);

            // Uma única ida ao banco: agrupa por status e deriva os totais
            var contagens = await query
                .GroupBy(o => o.Status)
                .Select(g => new { Status = g.Key, Qtd = g.Count() })
                .ToListAsync();

            var arquivados = new[] { StatusOcorrencia.ENCERRADA, StatusOcorrencia.CANCELADA };

            var resumo = new ResumoOcorrenciasDto
            {
                Total = contagens.Sum(c => c.Qtd),
                Arquivo = contagens.Where(c => arquivados.Contains(c.Status)).Sum(c => c.Qtd),
                PorStatus = contagens.ToDictionary(c => c.Status.ToString(), c => c.Qtd),
            };
            resumo.Ativas = resumo.Total - resumo.Arquivo;

            // Garante chave para todos os status, mesmo com contagem zero
            foreach (var s in Enum.GetValues<StatusOcorrencia>())
                resumo.PorStatus.TryAdd(s.ToString(), 0);

            return resumo;
        }

        public async Task<OcorrenciaDadosSensiveisDto> RevelarDadosSensiveisAsync(
            int ocorrenciaId,
            RevelarDadosRequest request,
            string ipOrigem,
            int usuarioId,
            string? userAgent)
        {
            // usuarioId vem do token, nunca do corpo: é quem o log de LGPD vai apontar.
            _logger.LogInformation(
                "Revelação de dados sensíveis. Ocorrência: {OcorrenciaId}, Usuário: {UsuarioId}",
                ocorrenciaId, usuarioId);

            await using var transaction = await _context.Database.BeginTransactionAsync();

            try
            {
                if (string.IsNullOrWhiteSpace(request.Justificativa) || request.Justificativa.Length < 10)
                    throw new InvalidOperationException(
                        "Justificativa obrigatória deve ter no mínimo 10 caracteres (compliance LGPD)");

                var usuario = await _context.Usuarios
                    .FirstOrDefaultAsync(u => u.Id == usuarioId && u.Ativo)
                    ?? throw new InvalidOperationException("Usuário inválido ou inativo");

                // Lista do que pode, não do que não pode. A regra anterior barrava
                // só CIDADAO — e como essas contas foram todas removidas quando o
                // solicitante virou owned entity, ela não barrava mais ninguém.
                var perfisAutorizados = new[]
                {
                    TipoUsuario.ATENDENTE, TipoUsuario.VISTORIADOR, TipoUsuario.ADMIN
                };

                if (!perfisAutorizados.Contains(usuario.TipoUsuario))
                    throw new UnauthorizedAccessException(
                        "Seu perfil não tem permissão para ver dados pessoais sem máscara.");

                var ocorrencia = await _context.Ocorrencias
                    .Include(o => o.Localizacao)
                    .Include(o => o.AvaliacaoRisco)
                    .Include(o => o.Arquivos)
                    .Where(o => o.DeletedAt == null)
                    .FirstOrDefaultAsync(o => o.Id == ocorrenciaId)
                    ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada");

                // Log LGPD obrigatório dentro da transação — se falhar, rollback
                var logAcesso = new LogAcessoLgpd
                {
                    UsuarioId = usuarioId,
                    OcorrenciaId = ocorrenciaId,
                    Acao = AcaoLgpd.VISUALIZOU,
                    IpOrigem = ipOrigem,
                    UserAgent = userAgent,
                    Justificativa = request.Justificativa,
                    RegistradoEm = DateTime.UtcNow
                };

                _context.LogsLgpd.Add(logAcesso);
                await _context.SaveChangesAsync();

                _logger.LogWarning(
                    "LGPD: Dados sensíveis acessados. Usuário: {Usuario}, Ocorrência: {Protocolo}, IP: {IP}",
                    usuario.Nome, ocorrencia.Protocolo, ipOrigem);

                await transaction.CommitAsync();

                return new OcorrenciaDadosSensiveisDto
                {
                    Id = ocorrencia.Id,
                    Protocolo = ocorrencia.Protocolo,
                    Status = ocorrencia.Status,

                    Solicitante = new CidadaoCompletoDto
                    {
                        Nome = ocorrencia.Solicitante.Nome,
                        Cpf = ocorrencia.Solicitante.Cpf ?? string.Empty,
                        Rg = ocorrencia.Solicitante.Rg,
                        OrgaoEmissor = ocorrencia.Solicitante.OrgaoEmissor,
                        Email = ocorrencia.Solicitante.Email ?? string.Empty,
                        Telefone = ocorrencia.Solicitante.Telefone,
                        Celular = ocorrencia.Solicitante.Celular
                    },

                    Localizacao = ocorrencia.Localizacao == null ? null : new LocalizacaoDto
                    {
                        Endereco = ocorrencia.Localizacao.Endereco,
                        Bairro = ocorrencia.Localizacao.Bairro,
                        Numero = ocorrencia.Localizacao.Numero,
                        Cep = ocorrencia.Localizacao.Cep,
                        Complemento = ocorrencia.Localizacao.Complemento,
                        Cidade = ocorrencia.Localizacao.Cidade,
                        Uf = ocorrencia.Localizacao.Uf,
                        Coordenada = ocorrencia.Localizacao.Coordenada,
                        Referencia = ocorrencia.Localizacao.Referencia,
                        NumeroIptu = ocorrencia.Localizacao.NumeroIptu
                    },

                    GrauRiscoInicial = ocorrencia.AvaliacaoRisco?.GrauRiscoInicial,
                    TipificacaoInicial = ocorrencia.AvaliacaoRisco?.TipificacaoInicial ?? new(),

                    UltimoAcesso = new AcessoLgpdDto
                    {
                        UsuarioQueAcessou = usuario.Nome,
                        DataHoraAcesso = logAcesso.RegistradoEm,
                        IpOrigem = ipOrigem
                    },

                    Documentos = ocorrencia.Arquivos
                        .Where(a => Enum.TryParse<TipoArquivo>(a.TipoArquivo, out _))
                        .Select(a => new DocumentoVisualizacao
                        {
                            NomeOriginal     = a.NomeOriginal,
                            TipoArquivo      = Enum.Parse<TipoArquivo>(a.TipoArquivo),
                            CaminhoRelativo  = a.CaminhoRelativo,
                            TamanhoBytes     = a.TamanhoBytes,
                            EnviadoPorUserId = a.EnviadoPorUserId,
                            EnviadoEm        = a.EnviadoEm
                        }).ToList()
                };
            }
            catch (UnauthorizedAccessException)
            {
                await transaction.RollbackAsync();
                throw;
            }
            catch (Exception ex)
            {
                await transaction.RollbackAsync();
                _logger.LogError(ex,
                    "Erro ao revelar dados sensíveis. Ocorrência: {OcorrenciaId}", ocorrenciaId);
                throw new InvalidOperationException("Erro ao acessar dados sensíveis. Tente novamente.", ex);
            }
        }

        public async Task<List<ArquivoListagemDto>> ListarArquivosAsync(
            int ocorrenciaId,
            string? tipoArquivo = null)
        {
            var existe = await _context.Ocorrencias
                .AnyAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null);

            if (!existe)
                throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            var query = _context.Arquivos
                .Include(a => a.Usuario)
                .Where(a => a.OcorrenciaId == ocorrenciaId)
                .AsQueryable();

            if (!string.IsNullOrWhiteSpace(tipoArquivo))
                query = query.Where(a => a.TipoArquivo == tipoArquivo);

            var arquivos = await query
                .OrderBy(a => a.TipoArquivo)
                .ThenBy(a => a.EnviadoEm)
                .ToListAsync();

            return arquivos.Select(a => new ArquivoListagemDto
            {
                Id              = a.Id,
                TipoArquivo     = a.TipoArquivo,
                NomeOriginal    = a.NomeOriginal,
                CaminhoRelativo = a.CaminhoRelativo,
                TamanhoBytes    = a.TamanhoBytes,
                EnviadoPor      = a.Usuario?.Nome,
                EnviadoEm       = a.EnviadoEm
            }).ToList();
        }

        public Task<GeracaoLoteResultadoDto> GerarDocumentosEmLoteAsync(GerarDocumentosLoteRequest request)
        {
            throw new NotImplementedException("Será implementado na Fase seguinte");
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // ASSINATURA DO MUNÍCIPE
        // ═══════════════════════════════════════════════════════════════════════════

        // ── Rascunho da vistoria ─────────────────────────────────────────────────

        public async Task<RascunhoVistoriaDto?> ObterRascunhoVistoriaAsync(int ocorrenciaId, int usuarioId)
        {
            var rascunho = await _context.RascunhosVistoria
                .AsNoTracking()
                .FirstOrDefaultAsync(r => r.OcorrenciaId == ocorrenciaId && r.UsuarioId == usuarioId);

            return rascunho == null
                ? null
                : new RascunhoVistoriaDto
                {
                    ConteudoJson = rascunho.ConteudoJson,
                    AtualizadoEm = rascunho.AtualizadoEm,
                };
        }

        public async Task<RascunhoVistoriaDto> SalvarRascunhoVistoriaAsync(
            int ocorrenciaId, int usuarioId, string conteudoJson)
        {
            var existe = await _context.Ocorrencias
                .AnyAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null);
            if (!existe)
                throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            var rascunho = await _context.RascunhosVistoria
                .FirstOrDefaultAsync(r => r.OcorrenciaId == ocorrenciaId && r.UsuarioId == usuarioId);

            if (rascunho == null)
            {
                rascunho = new Data.Entities.Tabelas.Ocorrencia.RascunhoVistoria
                {
                    OcorrenciaId = ocorrenciaId,
                    UsuarioId = usuarioId,
                };
                _context.RascunhosVistoria.Add(rascunho);
            }

            rascunho.ConteudoJson = conteudoJson;
            rascunho.AtualizadoEm = DateTime.UtcNow;

            await _context.SaveChangesAsync();

            return new RascunhoVistoriaDto
            {
                ConteudoJson = rascunho.ConteudoJson,
                AtualizadoEm = rascunho.AtualizadoEm,
            };
        }

        public async Task DescartarRascunhoVistoriaAsync(int ocorrenciaId, int usuarioId)
        {
            var rascunho = await _context.RascunhosVistoria
                .FirstOrDefaultAsync(r => r.OcorrenciaId == ocorrenciaId && r.UsuarioId == usuarioId);

            if (rascunho == null) return;   // já não existe: nada a fazer

            _context.RascunhosVistoria.Remove(rascunho);
            await _context.SaveChangesAsync();
        }

        public Task SalvarAssinaturaAsync(int ocorrenciaId, int vistoriaId, IFormFile arquivo, int usuarioId)
            // Nome determinístico: identifica a assinatura de cada vistoria sem migration.
            => SalvarAssinaturaInternaAsync(
                ocorrenciaId, vistoriaId, TipoArquivo.ASSINATURA_MUNICIPIO,
                $"assinatura_vistoria_{vistoriaId}.png", arquivo, usuarioId);

        public async Task SalvarAssinaturaVistoriadorAsync(
            int ocorrenciaId, int vistoriaId, int vistoriadorId, IFormFile arquivo, int usuarioId)
        {
            // A assinatura só vale para quem consta na equipe da vistoria: é o que dá
            // sentido a "quem assinou e quem falta" e impede assinar no lugar de outro.
            var equipe = await _context.Vistorias
                .Where(v => v.Id == vistoriaId && v.OcorrenciaId == ocorrenciaId)
                .Select(v => new[] { (int?)v.Vistoriador1Id, v.Vistoriador2Id, v.Vistoriador3Id, v.Vistoriador4Id })
                .FirstOrDefaultAsync()
                ?? throw new InvalidOperationException(
                    $"Vistoria {vistoriaId} não encontrada para a ocorrência {ocorrenciaId}.");

            if (!equipe.Contains(vistoriadorId))
                throw new InvalidOperationException(
                    $"O vistoriador {vistoriadorId} não faz parte da equipe da vistoria {vistoriaId}.");

            await SalvarAssinaturaInternaAsync(
                ocorrenciaId, vistoriaId, TipoArquivo.ASSINATURA_VISTORIADOR,
                $"assinatura_vistoriador_{vistoriadorId}_vistoria_{vistoriaId}.png",
                arquivo, usuarioId);
        }

        /// <summary>
        /// Gravação comum às assinaturas (munícipe e vistoriadores): salva o PNG na pasta
        /// de assinaturas da ocorrência e substitui o registro anterior de mesmo nome,
        /// de modo que reassinar não acumule arquivos órfãos no banco.
        /// </summary>
        private async Task SalvarAssinaturaInternaAsync(
            int ocorrenciaId,
            int vistoriaId,
            TipoArquivo tipo,
            string nomeArquivo,
            IFormFile arquivo,
            int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            // Garante que a vistoria pertence à ocorrência
            var vistoriaExiste = await _context.Vistorias
                .AnyAsync(v => v.Id == vistoriaId && v.OcorrenciaId == ocorrenciaId);
            if (!vistoriaExiste)
                throw new InvalidOperationException(
                    $"Vistoria {vistoriaId} não encontrada para a ocorrência {ocorrenciaId}.");

            var ms = new MemoryStream();
            await arquivo.CopyToAsync(ms);
            ms.Position = 0;

            string caminho;
            try
            {
                await _storageService.CriarEstruturaPastasAsync(ocorrencia.Protocolo);
                caminho = await _storageService.SalvarArquivoAsync(
                    ocorrencia.Protocolo, nomeArquivo, tipo, ms);
            }
            finally
            {
                await ms.DisposeAsync();
            }

            // Remove a assinatura anterior de mesmo nome, se existir
            var anterior = await _context.Arquivos
                .FirstOrDefaultAsync(a =>
                    a.OcorrenciaId == ocorrenciaId &&
                    a.TipoArquivo  == tipo.ToString() &&
                    a.NomeOriginal == nomeArquivo);

            if (anterior != null)
                _context.Arquivos.Remove(anterior);

            _context.Arquivos.Add(new Arquivo
            {
                OcorrenciaId     = ocorrenciaId,
                NomeOriginal     = nomeArquivo,
                TipoArquivo      = tipo.ToString(),
                CaminhoRelativo  = caminho,
                TamanhoBytes     = arquivo.Length,
                EnviadoPorUserId = usuarioId,
                EnviadoEm        = DateTime.UtcNow
            });

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Assinatura {Tipo} ({Nome}) salva para vistoria {VistoriaId} da ocorrência {Protocolo} por usuário {UsuarioId}",
                tipo, nomeArquivo, vistoriaId, ocorrencia.Protocolo, usuarioId);
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // CENTRAL DE DOCUMENTOS — pastas e uploads
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task<List<string>> ListarPastasAsync(int ocorrenciaId)
        {
            var ocorrencia = await _context.Ocorrencias
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            // União: pastas padrão + pastas físicas no storage + categorias custom no banco
            var pastas = new List<string>(Services.Storage.PastasArquivo.Padrao);

            var fisicas = await _storageService.ListarPastasAsync(ocorrencia.Protocolo);
            foreach (var p in fisicas)
                if (!pastas.Contains(p)) pastas.Add(p);

            var tiposNoBanco = await _context.Arquivos
                .Where(a => a.OcorrenciaId == ocorrenciaId)
                .Select(a => a.TipoArquivo)
                .Distinct()
                .ToListAsync();
            foreach (var t in tiposNoBanco)
                if (!Enum.TryParse<TipoArquivo>(t, out _) && !pastas.Contains(t))
                    pastas.Add(t);

            return pastas;
        }

        public async Task<List<string>> CriarPastaAsync(int ocorrenciaId, string nome, int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            var nomeSeguro = Services.Storage.PastasArquivo.SanitizarNome(nome);

            if (Services.Storage.PastasArquivo.Padrao.Contains(nomeSeguro, StringComparer.OrdinalIgnoreCase))
                throw new InvalidOperationException($"'{nomeSeguro}' já é uma pasta padrão da ocorrência.");

            await _storageService.CriarEstruturaPastasAsync(ocorrencia.Protocolo);
            await _storageService.CriarPastaAsync(ocorrencia.Protocolo, nomeSeguro);

            _logger.LogInformation(
                "Pasta '{Pasta}' criada para ocorrência {Protocolo} pelo usuário {UsuarioId}",
                nomeSeguro, ocorrencia.Protocolo, usuarioId);

            return await ListarPastasAsync(ocorrenciaId);
        }

        public async Task<int> AdicionarArquivosAsync(
            int ocorrenciaId, string pasta, List<IFormFile> arquivos, int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            // Pasta padrão → grava com o TipoArquivo correspondente;
            // pasta personalizada → o nome sanitizado vira a categoria.
            var tipoPadrao = Services.Storage.PastasArquivo.PorTipo
                .FirstOrDefault(kv => kv.Value.Equals(
                    Services.Storage.PastasArquivo.SanitizarNome(pasta), StringComparison.OrdinalIgnoreCase));
            var ehPadrao = tipoPadrao.Value != null;
            var categoria = ehPadrao
                ? tipoPadrao.Key.ToString()
                : Services.Storage.PastasArquivo.SanitizarNome(pasta);

            await _storageService.CriarEstruturaPastasAsync(ocorrencia.Protocolo);

            var total = 0;
            foreach (var arquivo in arquivos)
            {
                var extensao = Path.GetExtension(arquivo.FileName);
                var nomeUnico = $"{categoria}_{Guid.NewGuid()}{extensao}";

                var ms = new MemoryStream();
                await arquivo.CopyToAsync(ms);
                ms.Position = 0;

                string caminho;
                try
                {
                    caminho = ehPadrao
                        ? await _storageService.SalvarArquivoAsync(
                            ocorrencia.Protocolo, nomeUnico, tipoPadrao.Key, ms)
                        : await _storageService.SalvarArquivoEmPastaAsync(
                            ocorrencia.Protocolo, categoria, nomeUnico, ms);
                }
                finally
                {
                    await ms.DisposeAsync();
                }

                _context.Arquivos.Add(new Arquivo
                {
                    OcorrenciaId     = ocorrenciaId,
                    NomeOriginal     = arquivo.FileName,
                    TipoArquivo      = categoria,
                    CaminhoRelativo  = caminho,
                    TamanhoBytes     = arquivo.Length,
                    EnviadoPorUserId = usuarioId,
                    EnviadoEm        = DateTime.UtcNow,
                });
                total++;
            }

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "{Count} arquivo(s) adicionados à pasta '{Pasta}' da ocorrência {Protocolo}",
                total, categoria, ocorrencia.Protocolo);

            return total;
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // RETORNO DO RELATÓRIO ASSINADO / ACOMPANHAMENTO
        // ═══════════════════════════════════════════════════════════════════════════

        public async Task SalvarRelatorioAssinadoAsync(int ocorrenciaId, IFormFile arquivo, int usuarioId)
        {
            var ocorrencia = await _context.Ocorrencias
                .FirstOrDefaultAsync(o => o.Id == ocorrenciaId && o.DeletedAt == null)
                ?? throw new InvalidOperationException($"Ocorrência {ocorrenciaId} não encontrada.");

            // Nome determinístico: um relatório assinado por ocorrência (substituição)
            var nomeArquivo = $"relatorio_assinado_{ocorrenciaId}.pdf";

            var ms = new MemoryStream();
            await arquivo.CopyToAsync(ms);
            ms.Position = 0;

            string caminho;
            try
            {
                await _storageService.CriarEstruturaPastasAsync(ocorrencia.Protocolo);
                caminho = await _storageService.SalvarArquivoAsync(
                    ocorrencia.Protocolo, nomeArquivo, TipoArquivo.RELATORIO_ASSINADO, ms);
            }
            finally
            {
                await ms.DisposeAsync();
            }

            var anterior = await _context.Arquivos.FirstOrDefaultAsync(a =>
                a.OcorrenciaId == ocorrenciaId &&
                a.TipoArquivo  == TipoArquivo.RELATORIO_ASSINADO.ToString() &&
                a.NomeOriginal == nomeArquivo);
            if (anterior != null)
                _context.Arquivos.Remove(anterior);

            _context.Arquivos.Add(new Arquivo
            {
                OcorrenciaId     = ocorrenciaId,
                NomeOriginal     = nomeArquivo,
                TipoArquivo      = TipoArquivo.RELATORIO_ASSINADO.ToString(),
                CaminhoRelativo  = caminho,
                TamanhoBytes     = arquivo.Length,
                EnviadoPorUserId = usuarioId,
                EnviadoEm        = DateTime.UtcNow,
            });

            await _context.SaveChangesAsync();

            _logger.LogInformation(
                "Relatório assinado (PDF) salvo para ocorrência {Protocolo} pelo usuário {UsuarioId}",
                ocorrencia.Protocolo, usuarioId);
        }

        public async Task<(Stream Conteudo, string Nome, string ContentType)?> ObterRelatorioAcompanhamentoAsync(
            string protocolo, string cpf)
        {
            var ocorrencia = await _context.Ocorrencias
                .Include(o => o.Arquivos)
                .Where(o => o.DeletedAt == null)
                .FirstOrDefaultAsync(o => o.Protocolo == protocolo)
                ?? throw new InvalidOperationException($"Protocolo '{protocolo}' não encontrado.");

            // Mesma porta da consulta pública: CPF, celular ou telefone fixo.
            if (!TemComoConferir(ocorrencia.Solicitante))
                throw new InvalidOperationException(SEM_COMO_CONFERIR);

            if (!ConfereSolicitante(ocorrencia.Solicitante, cpf))
                throw new UnauthorizedAccessException(
                    "O CPF ou celular informado não corresponde ao solicitante desta ocorrência.");

            // Prefere o PDF assinado; sem ele, cai para o relatório final gerado (.docx)
            var arquivo = ocorrencia.Arquivos
                .Where(a => a.TipoArquivo == TipoArquivo.RELATORIO_ASSINADO.ToString())
                .OrderByDescending(a => a.EnviadoEm)
                .FirstOrDefault()
                ?? ocorrencia.Arquivos
                .Where(a => a.TipoArquivo == TipoArquivo.RELATORIO_FINAL.ToString())
                .OrderByDescending(a => a.EnviadoEm)
                .FirstOrDefault();

            if (arquivo == null)
                return null;

            var stream = await _storageService.LerArquivoAsync(arquivo.CaminhoRelativo);
            var contentType = arquivo.NomeOriginal.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase)
                ? "application/pdf"
                : "application/vnd.openxmlformats-officedocument.wordprocessingml.document";

            return (stream, $"relatorio_{protocolo}{Path.GetExtension(arquivo.NomeOriginal)}", contentType);
        }

        // ═══════════════════════════════════════════════════════════════════════════
        // HELPERS PRIVADOS
        // ═══════════════════════════════════════════════════════════════════════════

        /// <summary>
        /// Consulta com os mesmos filtros da listagem, sem paginar nem projetar.
        /// Existe para a exportação reaproveitar o recorte exato da tela — se o
        /// filtro mudar aqui, a planilha acompanha sozinha.
        /// </summary>
        public IQueryable<Data.Entities.Tabelas.Ocorrencia.Ocorrencia> ConsultaFiltrada(
            FiltroOcorrenciaDto filtros) =>
            AplicarFiltros(_context.Ocorrencias.Where(o => o.DeletedAt == null), filtros);

        private IQueryable<Data.Entities.Tabelas.Ocorrencia.Ocorrencia> AplicarFiltros(
            IQueryable<Data.Entities.Tabelas.Ocorrencia.Ocorrencia> query,
            FiltroOcorrenciaDto filtros)
        {
            if (filtros.Status.HasValue)
                query = query.Where(o => o.Status == filtros.Status.Value);

            // Recorte fluxo vivo × arquivo (abas Ativas / Histórico)
            if (filtros.Situacao == SituacaoOcorrencia.ATIVAS)
                query = query.Where(o => o.Status != StatusOcorrencia.ENCERRADA
                                      && o.Status != StatusOcorrencia.CANCELADA);
            else if (filtros.Situacao == SituacaoOcorrencia.ARQUIVO)
                query = query.Where(o => o.Status == StatusOcorrencia.ENCERRADA
                                      || o.Status == StatusOcorrencia.CANCELADA);

            if (filtros.GrauRiscoInicial.HasValue)
                query = query.Where(o => o.AvaliacaoRisco != null &&
                                         o.AvaliacaoRisco.GrauRiscoInicial == filtros.GrauRiscoInicial.Value);

            if (filtros.Emergencia.HasValue)
                query = query.Where(o => o.AvaliacaoRisco != null &&
                                         o.AvaliacaoRisco.Emergencia == filtros.Emergencia.Value);

            if (filtros.VistoriadorId.HasValue)
                query = query.Where(o => o.Agendamentos.Any(a =>
                    a.Vistoriador1Id == filtros.VistoriadorId.Value ||
                    a.Vistoriador2Id == filtros.VistoriadorId.Value));

            if (filtros.DataInicio.HasValue)
                query = query.Where(o => o.AbertaEm >= filtros.DataInicio.Value);

            if (filtros.DataFim.HasValue)
                query = query.Where(o => o.AbertaEm <= filtros.DataFim.Value);

            if (!string.IsNullOrWhiteSpace(filtros.Protocolo))
                query = query.Where(o => o.Protocolo.Contains(filtros.Protocolo));

            if (!string.IsNullOrWhiteSpace(filtros.Bairro))
                query = query.Where(o => o.Localizacao != null &&
                                         o.Localizacao.Bairro.Contains(filtros.Bairro));

            if (!string.IsNullOrWhiteSpace(filtros.CpfInicio))
            {
                var prefixo = new string(filtros.CpfInicio.Where(char.IsDigit).ToArray());
                if (prefixo.Length > 0)
                    query = query.Where(o => o.Solicitante.Cpf != null &&
                                             o.Solicitante.Cpf.StartsWith(prefixo));
            }

            return query;
        }

        private OcorrenciaDetalheDto MapearDetalhe(Data.Entities.Tabelas.Ocorrencia.Ocorrencia o)
        {
            return new OcorrenciaDetalheDto
            {
                Id = o.Id,
                Protocolo = o.Protocolo,
                Status = o.Status,
                DescricaoProblema = o.DescricaoProblema,

                Solicitante = new CidadaoMascaradoDto
                {
                    Nome = MascaramentoHelper.MascararNome(o.Solicitante.Nome),
                    Cpf = MascaramentoHelper.MascararCpf(o.Solicitante.Cpf ?? string.Empty),
                    Email = MascaramentoHelper.MascararEmail(o.Solicitante.Email ?? string.Empty),
                    Telefone = MascaramentoHelper.MascararTelefone(o.Solicitante.Telefone ?? string.Empty)
                },

                Localizacao = o.Localizacao == null ? null : new LocalizacaoDto
                {
                    Endereco = o.Localizacao.Endereco,
                    Bairro = o.Localizacao.Bairro,
                    Numero = o.Localizacao.Numero,
                    Cep = o.Localizacao.Cep,
                    Complemento = o.Localizacao.Complemento,
                    Cidade = o.Localizacao.Cidade,
                    Uf = o.Localizacao.Uf,
                    Coordenada = o.Localizacao.Coordenada,
                    Referencia = o.Localizacao.Referencia,
                    NumeroIptu = o.Localizacao.NumeroIptu
                },

                AvaliacaoRisco = o.AvaliacaoRisco == null ? null : new AvaliacaoRiscoDto
                {
                    Id = o.AvaliacaoRisco.Id,
                    TipificacaoInicial = o.AvaliacaoRisco.TipificacaoInicial,
                    GrauRiscoInicial = o.AvaliacaoRisco.GrauRiscoInicial,
                    NomeAgenteTriage = o.AvaliacaoRisco.AbertaPorUsuario?.Nome,
                    RequisicaoSetorDocumento = o.AvaliacaoRisco.RequisicaoSetorDocumento,
                    Emergencia = o.AvaliacaoRisco.Emergencia,
                    RegistradoEm = o.AvaliacaoRisco.RegistradoEm,
                    AtualizadoEm = o.AvaliacaoRisco.AtualizadoEm
                },

                GrauRiscoEfetivo = o.Vistorias.Any()
                    ? o.Vistorias.OrderByDescending(v => v.Numero).First().GrauRiscoEncontrado
                    : (o.AvaliacaoRisco != null ? o.AvaliacaoRisco.GrauRiscoInicial.ToString() : null),

                Agendamentos = o.Agendamentos
                    .OrderBy(a => a.Numero)
                    .Select(a => new AgendamentoVistoriaDto
                    {
                        Id = a.Id,
                        Numero = a.Numero,
                        Status = a.Status.ToString(),
                        Data = a.Data,
                        Turno = a.Turno?.ToString(),
                        Vistoriador1Id = a.Vistoriador1Id,
                        NomeVistoriador1 = a.Vistoriador1?.Nome,
                        MatriculaVistoriador1 = a.Vistoriador1?.Matricula,
                        Vistoriador2Id = a.Vistoriador2Id,
                        NomeVistoriador2 = a.Vistoriador2?.Nome,
                        MatriculaVistoriador2 = a.Vistoriador2?.Matricula,
                        Vistoriador3Id = a.Vistoriador3Id,
                        NomeVistoriador3 = a.Vistoriador3?.Nome,
                        MatriculaVistoriador3 = a.Vistoriador3?.Matricula,
                        Vistoriador4Id = a.Vistoriador4Id,
                        NomeVistoriador4 = a.Vistoriador4?.Nome,
                        MatriculaVistoriador4 = a.Vistoriador4?.Matricula,
                        AgendadoPor = a.AgendadoPor.Nome,
                        AgendadoEm = a.AgendadoEm,
                        Tentativas = a.Tentativas
                            .OrderBy(t => t.NumeroTentativa)
                            .Select(t => new TentativaVistoriaDto
                            {
                                Id = t.Id,
                                NumeroTentativa = t.NumeroTentativa,
                                DataHoraTentativa = t.DataHoraTentativa,
                                Observacao = t.Observacao
                            }).ToList()
                    }).ToList(),

                Vistorias = o.Vistorias
                    .OrderBy(v => v.Numero)
                    .Select(v => new VistoriaDto
                    {
                        Id = v.Id,
                        Numero = v.Numero,
                        AgendamentoId = v.AgendamentoId,
                        DataVistoria = v.DataVistoria,
                        HorarioInicio = v.HorarioInicio,
                        HorarioTermino = v.HorarioTermino,
                        DescricaoDoLocal = v.DescricaoDoLocal,
                        CaracterizacaoDoLocal = v.CaracterizacaoDoLocal,
                        Edificacao = v.Edificacao,
                        Estrutura = v.Estrutura,
                        NumeroMoradias = v.NumeroMoradias,
                        NumeroComodos = v.NumeroComodos,
                        NumeroPavimentos = v.NumeroPavimentos,
                        NumeroMoradiasNoLote = v.NumeroMoradiasNoLote,
                        PossuiUnidadeFamiliar = v.PossuiUnidadeFamiliar,
                        NumeroAdultos = v.NumeroAdultos,
                        NumeroCriancas = v.NumeroCriancas,
                        NumeroIdosos = v.NumeroIdosos,
                        NumeroDeficientes = v.NumeroDeficientes,
                        TotalMoradores = v.TotalMoradores,
                        TipoRisco = v.TipoRisco,
                        GrauRiscoEncontrado = v.GrauRiscoEncontrado,
                        TipificacaoOcorrencia = v.TipificacaoOcorrencia,
                        RegimeOcupacao = v.RegimeOcupacao,
                        Motivacao = v.Motivacao,
                        AreasAfetadas = v.AreasAfetadas,
                        Interdicao = v.Interdicao,
                        Remocao = v.Remocao,
                        Orientacoes = v.Orientacoes,
                        Observacoes = v.Observacoes,
                        EncaminhamentosDeCampo = v.EncaminhamentosDeCampo,
                        Vistoriador1Id = v.Vistoriador1Id,
                        Vistoriador2Id = v.Vistoriador2Id,
                        Vistoriador3Id = v.Vistoriador3Id,
                        Vistoriador4Id = v.Vistoriador4Id,
                        NomeVistoriador1 = v.Vistoriador1?.Nome ?? string.Empty,
                        MatriculaVistoriador1 = v.Vistoriador1?.Matricula,
                        NomeVistoriador2 = v.Vistoriador2?.Nome,
                        MatriculaVistoriador2 = v.Vistoriador2?.Matricula,
                        NomeVistoriador3 = v.Vistoriador3?.Nome,
                        MatriculaVistoriador3 = v.Vistoriador3?.Matricula,
                        NomeVistoriador4 = v.Vistoriador4?.Nome,
                        MatriculaVistoriador4 = v.Vistoriador4?.Matricula,
                        RegistradoPor = v.RegistradoPor.Nome,
                        RegistradoEm = v.RegistradoEm
                    }).ToList(),

                Notificados = o.Notificados.Select(n => new NotificadoDto
                {
                    Id = n.Id,
                    Nome = n.Nome,
                    RgCpf = n.RgCpf,
                    DataNotificacao = n.DataNotificacao,
                    FormaRecebimento = n.FormaRecebimento.ToString(),
                    RegistradoPor = n.RegistradoPor.Nome,
                    RegistradoEm = n.RegistradoEm
                }).ToList(),

                EncaminhamentoFinal = o.EncaminhamentoFinal == null ? null : new EncaminhamentoFinalDto
                {
                    Id = o.EncaminhamentoFinal.Id,
                    Encaminhamentos = o.EncaminhamentoFinal.Encaminhamentos,
                    RetornoEncaminhamentos = o.EncaminhamentoFinal.RetornoEncaminhamentos,
                    RelatorioVistoria = o.EncaminhamentoFinal.RelatorioVistoria == null ? null : new DocumentoVisualizacao
                    {
                        NomeOriginal = o.EncaminhamentoFinal.RelatorioVistoria.NomeOriginal,
                        TipoArquivo = Enum.Parse<TipoArquivo>(o.EncaminhamentoFinal.RelatorioVistoria.TipoArquivo),
                        CaminhoRelativo = o.EncaminhamentoFinal.RelatorioVistoria.CaminhoRelativo,
                        TamanhoBytes = o.EncaminhamentoFinal.RelatorioVistoria.TamanhoBytes,
                        EnviadoPorUserId = o.EncaminhamentoFinal.RelatorioVistoria.EnviadoPorUserId,
                        EnviadoEm = o.EncaminhamentoFinal.RelatorioVistoria.EnviadoEm
                    },
                    RegistradoPor = o.EncaminhamentoFinal.RegistradoPor.Nome,
                    RegistradoEm = o.EncaminhamentoFinal.RegistradoEm,
                    AtualizadoEm = o.EncaminhamentoFinal.AtualizadoEm
                },

                Arquivos = o.Arquivos
                    .Where(a => Enum.TryParse<TipoArquivo>(a.TipoArquivo, out _))
                    .Select(a => new DocumentoVisualizacao
                    {
                        NomeOriginal    = a.NomeOriginal,
                        TipoArquivo     = Enum.Parse<TipoArquivo>(a.TipoArquivo),
                        CaminhoRelativo = a.CaminhoRelativo,
                        TamanhoBytes    = a.TamanhoBytes,
                        EnviadoPorUserId = a.EnviadoPorUserId,
                        EnviadoEm       = a.EnviadoEm
                    }).ToList(),

                // Nulo quando a ocorrência veio do portal público (sem usuário autenticado)
                CriadoPor = o.CriadoPor?.Nome,
                AbertaEm = o.AbertaEm,
                AtualizadoEm = o.AtualizadoEm
            };
        }

        /// <summary>
        /// Mensagem devolvida quando a ocorrência não guarda nenhum dado conferível.
        /// Fica aqui para as duas portas públicas (consulta e relatório) dizerem o mesmo.
        /// </summary>
        public const string SEM_COMO_CONFERIR =
            "Este protocolo não tem CPF nem telefone registrados, então não é possível confirmar sua identidade pela internet. Procure a Defesa Civil de Sabará com um documento para consultar o andamento.";

        /// <summary>
        /// Confere a identidade do solicitante na consulta pública, aceitando
        /// <b>CPF, celular ou telefone fixo</b> — só o CPF deixaria de fora quem abriu
        /// o chamado por telefone, já que o documento virou opcional.
        /// </summary>
        /// <remarks>
        /// Compara só dígitos. Um valor <b>vazio nunca confere</b>: antes, ocorrência sem
        /// CPF guardava string vazia e qualquer texto sem dígito ("-", "abc") era
        /// normalizado para vazio também, abrindo a consulta para quem soubesse o
        /// protocolo — que é sequencial.
        /// </remarks>
        private static bool ConfereSolicitante(
            Data.Entities.Tabelas.Ocorrencia.SolicitanteOcorrencia? solicitante,
            string informado)
        {
            var digitado = SomenteDigitos(informado);
            if (string.IsNullOrEmpty(digitado)) return false;

            string?[] guardados = { solicitante?.Cpf, solicitante?.Celular, solicitante?.Telefone };
            foreach (var guardado in guardados)
            {
                var valor = SomenteDigitos(guardado);
                if (!string.IsNullOrEmpty(valor) && valor == digitado) return true;
            }
            return false;
        }

        /// <summary>`true` quando há ao menos um dado capaz de identificar o solicitante.</summary>
        private static bool TemComoConferir(
            Data.Entities.Tabelas.Ocorrencia.SolicitanteOcorrencia? solicitante) =>
            !string.IsNullOrEmpty(SomenteDigitos(solicitante?.Cpf))
            || !string.IsNullOrEmpty(SomenteDigitos(solicitante?.Celular))
            || !string.IsNullOrEmpty(SomenteDigitos(solicitante?.Telefone));

        /// <summary>Mantém apenas os dígitos — usado para normalizar CPF antes de gravar/comparar.</summary>
        private static string? SomenteDigitos(string? valor) =>
            string.IsNullOrWhiteSpace(valor)
                ? null
                : new string(valor.Where(char.IsDigit).ToArray());

        private async Task<int> ObterProximoNumeroSequenceAsync()
        {
            try
            {
                var resultado = await _context.Database
                    .SqlQuery<int>($"SELECT nextval('seq_protocolo_ano')")
                    .ToListAsync();

                var proximo = resultado.FirstOrDefault();
                if (proximo == 0)
                    throw new InvalidOperationException("Falha ao obter número da sequence");

                return proximo;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Erro ao obter próximo número da sequence");
                throw new InvalidOperationException("Erro ao gerar protocolo. Tente novamente.", ex);
            }
        }

        private async Task RegistrarLogLgpdAsync(int? usuarioId, int ocorrenciaId, AcaoLgpd acao)
        {
            try
            {
                _context.LogsLgpd.Add(new LogAcessoLgpd
                {
                    UsuarioId = usuarioId,
                    OcorrenciaId = ocorrenciaId,
                    Acao = acao,
                    IpOrigem = "Sistema",
                    RegistradoEm = DateTime.UtcNow
                });
                await _context.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Falha ao registrar log LGPD para usuário {UsuarioId}", usuarioId);
            }
        }
    }
}
